"""The user's own facts (Profile/), found line by line for questions about them.

Profile files are short, one fact per line ("Thai name: ...", "- Lives in Bangkok"). Chunked like any
note, a 300-character about.md loses to long documents that merely share a word, so a question like
"what is my thai name" never sees it. Here every line is its own fact, titled with its file and
heading, and ranked two ways:

- keywords, with a few synonyms for how people ask about themselves ("birthday" finds "date of birth"),
  weighted by how rare the word is across the profile;
- meaning, with the same embedding model as the index (vectors cached in memory by text, so only
  new or edited lines are ever embedded).

The two rankings are fused (RRF, as in the retriever) and the best facts go first in the prompt.
Without Ollama it falls back to keywords. Guesses (hunches.md) are never facts.
"""
from __future__ import annotations

import logging
import math
import re
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Tuple

logger = logging.getLogger(__name__)

PROFILE_DIR = "Profile"
# Not facts about the user: Jarvis's own unconfirmed guesses.
NOT_FACTS = frozenset({"hunches.md"})
# Folders of whole documents, not facts (forms are answers given once; the resume is a PDF).
SKIP_DIRS = frozenset({"forms", "resume", "documents"})
BUDGET_CHARS = 5000  # ~1.2k tokens of facts at most
MAX_FACTS = 40
RRF_K = 20  # small lists: a lower k lets the top ranks count for more
MIN_COSINE = 0.5  # a fact with no shared word must at least be this close in meaning
COSINE_SLACK = 0.12  # ...and within this of the best fact

# Which paths count as guesses wherever retrieval happens (the vault-relative form).
NOT_FACT_PATHS = frozenset(f"{PROFILE_DIR}/{name}" for name in NOT_FACTS)

_STOPWORDS = frozenset(
    "a about all am an and any are as at be been by can could did do does for from give has have how "
    "i im i'm in into is it its just know let look me mine my myself of on or page pages please s "
    "say see should show tell that the their them there these this those to u up was we were what "
    "whats what's when where which who whom whose why will with would you your".split()
)

# How people ask about themselves -> how profiles tend to say it. Both sides are stems (see _stem).
_SYNONYMS: Dict[str, Tuple[str, ...]] = {
    "birthday": ("birth", "born", "dob"),
    "born": ("birth", "birthday", "dob"),
    "old": ("age", "birth", "born", "dob"),
    "age": ("birth", "born", "dob"),
    "live": ("address", "city", "location", "based", "home", "reside"),
    "home": ("address", "city", "live", "location"),
    "location": ("address", "city", "live", "based"),
    "from": ("hometown", "nationality", "born"),
    "nationality": ("citizen", "citizenship", "passport"),
    "phone": ("mobile", "number", "contact"),
    "number": ("phone", "mobile"),
    "email": ("mail", "contact"),
    "job": ("work", "role", "position", "company", "employer", "title"),
    "work": ("job", "role", "company", "employer"),
    "company": ("employer", "work", "job"),
    "salary": ("pay", "ctc", "compensation"),
    "study": ("education", "university", "college", "degree", "school"),
    "studi": ("education", "university", "college", "degree", "school"),
    "university": ("college", "education", "degree"),
    "college": ("university", "education", "degree"),
    "school": ("education", "university", "college"),
    "degree": ("education", "university", "major"),
    "hobbi": ("hobby", "interest", "enjoy", "like", "fun"),
    "interest": ("hobby", "like", "enjoy"),
    "like": ("favourite", "favorite", "love", "enjoy", "prefer"),
    "favourite": ("favorite", "like", "love", "prefer"),
    "favorite": ("favourite", "like", "love", "prefer"),
    "love": ("favourite", "favorite", "like"),
    "language": ("speak", "fluent", "native"),
    "speak": ("language", "fluent", "native"),
    "tall": ("height",),
    "height": ("tall",),
    "weigh": ("weight",),
    "sister": ("sibling", "family"),
    "brother": ("sibling", "family"),
    "mom": ("mother", "parent", "family"),
    "mum": ("mother", "parent", "family"),
    "dad": ("father", "parent", "family"),
    "parent": ("mother", "father", "family"),
    "wife": ("spouse", "partner", "married"),
    "husband": ("spouse", "partner", "married"),
    "girlfriend": ("partner",),
    "boyfriend": ("partner",),
    "skill": ("skills", "know", "experience", "proficient"),
    "goal": ("goals", "plan", "want", "aim", "ambition"),
    "name": ("called", "nickname"),
    "call": ("name", "nickname"),
}


def _stem(word: str) -> str:
    """Crude but stable: enough that 'hobbies' meets 'hobby', 'lives' meets 'live', 'languages' meets 'language'."""
    if len(word) <= 3:
        return word
    if word.endswith("ies") or word.endswith("ied"):
        return word[:-3] + "i"
    if word.endswith("y"):
        return word[:-1] + "i"
    if word.endswith("ing") and len(word) >= 6:
        return word[:-3]
    if word.endswith("ed") and len(word) >= 5:
        return word[:-2]
    if word.endswith(("sses", "xes", "zes", "ches", "shes")):
        return word[:-2]
    if word.endswith("s") and not word.endswith("ss"):
        return word[:-1]
    return word


def tokens(text: str) -> List[str]:
    words = re.findall(r"[^\W_]+", text.casefold().replace("’", "'").replace("'s", ""))
    return [_stem(w) for w in words if w not in _STOPWORDS and (len(w) >= 2 or not w.isascii())]


_SYNONYMS_BY_STEM: Dict[str, Tuple[str, ...]] = {}
for _word, _alikes in _SYNONYMS.items():
    _SYNONYMS_BY_STEM[_stem(_word)] = _SYNONYMS_BY_STEM.get(_stem(_word), ()) + _alikes


def _expanded(query_tokens: Sequence[str]) -> Dict[str, float]:
    """Query stems with weights: the words asked 1.0, their synonyms 0.6."""
    weights: Dict[str, float] = {t: 1.0 for t in query_tokens}
    for t in query_tokens:
        for synonym in _SYNONYMS_BY_STEM.get(t, ()):
            stem = _stem(synonym)
            weights.setdefault(stem, 0.6)
    return weights


@dataclass(frozen=True)
class Fact:
    path: str  # vault-relative, e.g. Profile/about.md
    heading: str  # nearest heading above the line, "" if none
    text: str  # the line itself, list markers removed

    @property
    def title(self) -> str:
        topic = Path(self.path).stem.replace("-", " ").replace("_", " ")
        return f"{topic} › {self.heading}" if self.heading else topic

    @property
    def embed_text(self) -> str:
        return f"{self.title}: {self.text}"


_LIST_MARK = re.compile(r"^\s*(?:[-*+]\s+(?:\[[ xX]\]\s+)?|\d+[.)]\s+)")


def parse_facts(path: str, text: str) -> List[Fact]:
    """One fact per non-empty line; headings become context, front matter and comments are skipped."""
    facts: List[Fact] = []
    heading = ""
    lines = text.splitlines()
    i = 0
    if lines and lines[0].strip() == "---":  # YAML front matter
        end = next((j for j in range(1, len(lines)) if lines[j].strip() == "---"), None)
        i = end + 1 if end is not None else 0
    in_comment = False
    for raw in lines[i:]:
        line = raw.strip()
        if in_comment:
            in_comment = "-->" not in line
            continue
        if line.startswith("<!--"):
            in_comment = "-->" not in line
            continue
        if not line or set(line) <= set("-=*_|: "):
            continue
        if line.startswith("#"):
            heading = line.lstrip("#").strip()
            continue
        body = _LIST_MARK.sub("", line).strip()
        if body:
            facts.append(Fact(path, heading, body))
    return facts


class ProfileFacts:
    """Facts from <vault>/Profile, reloaded only when a file changes; fact vectors cached by text."""

    def __init__(self, vault_root: Path):
        self.root = Path(vault_root)
        self._files: Dict[str, Tuple[Tuple[int, int], List[Fact]]] = {}
        self._vectors: Dict[str, List[float]] = {}

    def _profile_files(self) -> List[Path]:
        folder = self.root / PROFILE_DIR
        if not folder.is_dir():
            return []
        found = [p for p in folder.glob("*.md") if p.name not in NOT_FACTS]
        for sub in folder.iterdir():
            if sub.is_dir() and sub.name not in SKIP_DIRS and not sub.name.startswith("."):
                found.extend(sub.glob("*.md"))
        return sorted(found)

    def facts(self) -> List[Fact]:
        seen: set = set()
        out: List[Fact] = []
        for file in self._profile_files():
            rel = file.relative_to(self.root).as_posix()
            seen.add(rel)
            try:
                stat = file.stat()
                key = (stat.st_mtime_ns, stat.st_size)
                cached = self._files.get(rel)
                if cached is None or cached[0] != key:
                    cached = (key, parse_facts(rel, file.read_text(encoding="utf-8", errors="replace")))
                    self._files[rel] = cached
            except OSError:
                continue
            out.extend(cached[1])
        for gone in set(self._files) - seen:
            del self._files[gone]
        return out

    async def _cosines(self, query: str, facts: List[Fact], embedder) -> Optional[List[float]]:
        """Cosine of the query to each fact, or None when the embedder is unavailable."""
        if embedder is None or not facts:
            return None
        try:
            missing = list(dict.fromkeys(f.embed_text for f in facts if f.embed_text not in self._vectors))
            for start in range(0, len(missing), 32):
                batch = missing[start : start + 32]
                vectors = await embedder.embed_batch([embedder.document_input(t) for t in batch])
                self._vectors.update(zip(batch, vectors))
            q = await embedder.embed_query(query)
        except Exception as exc:  # noqa: BLE001 - keywords still work without Ollama
            logger.warning("profile facts: no embeddings (%s); keywords only", type(exc).__name__)
            return None
        qn = math.sqrt(sum(x * x for x in q)) or 1.0
        out = []
        for f in facts:
            v = self._vectors[f.embed_text]
            vn = math.sqrt(sum(x * x for x in v)) or 1.0
            out.append(sum(a * b for a, b in zip(q, v)) / (qn * vn))
        # Keep the cache to what the profile holds now.
        live = {f.embed_text for f in facts}
        for stale in [t for t in self._vectors if t not in live]:
            del self._vectors[stale]
        return out

    async def relevant(self, query: str, embedder=None, everything: bool = False) -> List[Fact]:
        """The facts that bear on the question, best first. everything=True: the whole profile, ranked."""
        facts = self.facts()
        if not facts:
            return []
        weights = _expanded(tokens(query))
        fact_tokens = [set(tokens(f"{f.title} {f.text}")) for f in facts]
        n = len(facts)
        idf = {t: math.log(1 + n / (1 + sum(1 for ft in fact_tokens if t in ft))) for t in weights}
        lexical = [sum(w * idf[t] for t, w in weights.items() if t in ft) for ft in fact_tokens]
        cosines = await self._cosines(query, facts, embedder)

        rankings = [[i for i in sorted(range(n), key=lambda i: -lexical[i]) if lexical[i] > 0]]
        if cosines is not None:
            best = max(cosines)
            floor = max(MIN_COSINE, best - COSINE_SLACK)
            rankings.append([i for i in sorted(range(n), key=lambda i: -cosines[i]) if cosines[i] >= floor])
        scores: Dict[int, float] = {}
        for ranking in rankings:
            for rank, i in enumerate(ranking, start=1):
                scores[i] = scores.get(i, 0.0) + 1.0 / (RRF_K + rank)
        ranked = sorted(scores, key=lambda i: -scores[i])
        if everything:
            ranked += [i for i in range(n) if i not in scores]
        return [facts[i] for i in ranked[:MAX_FACTS]] if not everything else [facts[i] for i in ranked]


def as_blocks(facts: List[Fact], budget_chars: int = BUDGET_CHARS) -> List[Tuple[str, str]]:
    """(path, text) per file, files in order of their best fact, lines under their headings."""
    order: List[str] = []
    grouped: Dict[str, List[Fact]] = {}
    used = 0
    for fact in facts:
        cost = len(fact.text) + len(fact.heading) + 6
        if used + cost > budget_chars:
            break
        used += cost
        if fact.path not in grouped:
            order.append(fact.path)
            grouped[fact.path] = []
        grouped[fact.path].append(fact)
    blocks = []
    for path in order:
        lines, heading = [], None
        for fact in grouped[path]:
            if fact.heading and fact.heading != heading:
                lines.append(f"## {fact.heading}")
                heading = fact.heading
            lines.append(f"- {fact.text}")
        blocks.append((path, "\n".join(lines)))
    return blocks


_FIRST_PERSON = re.compile(r"\b(i|i'm|im|i've|me|my|mine|myself)\b", re.I)
_WHOLE_PROFILE = re.compile(
    r"\babout me\b|\bwho am i\b|\babout myself\b|\bmy profile\b|\bwhat do you know about me\b|\beverything about me\b", re.I
)


def is_about_user(query: str) -> bool:
    return bool(_FIRST_PERSON.search(query or ""))


def wants_whole_profile(query: str) -> bool:
    return bool(_WHOLE_PROFILE.search(query or ""))


_instances: Dict[str, ProfileFacts] = {}


def for_vault(vault_root) -> ProfileFacts:
    key = str(Path(vault_root).resolve())
    if key not in _instances:
        _instances[key] = ProfileFacts(Path(vault_root))
    return _instances[key]


async def pinned_blocks(query: str, vault_root, embedder=None) -> List[Tuple[str, str]]:
    """Profile facts to put first in a vault answer's prompt; [] for questions not about the user."""
    if not is_about_user(query):
        return []
    store = for_vault(vault_root)
    facts = await store.relevant(query, embedder, everything=wants_whole_profile(query))
    return as_blocks(facts)


# -- Form fields answered straight from a "Label: value" line ------------------------------------

_LABELLED = re.compile(r"^(?:\*\*)?([^:*]{1,40}?)(?:\*\*)?\s*:\s*(.+)$")
_FIELD_FILLER = frozenset("what whats is are your you my please enter provide the a an of do have in optional required us".split())
# "My Thai name is ...": a sentence that states one field.
_STATED = re.compile(r"^(?:my|our)\s+([^,.;:]{1,40}?)\s+(?:is|are)\s+(.+)$", re.I)


def field_key(label: str) -> str:
    """A form label or fact label reduced to its meaning words: "What is your Thai name?" -> "thai name"."""
    text = label.casefold().replace("’", "'").replace("'s ", " ").replace("'", "")
    words = [w for w in re.findall(r"[^\W_]+", text) if w not in _FIELD_FILLER]
    return " ".join(words)


def labelled_answer(question: str, vault_root) -> Optional[Tuple[str, str]]:
    """(value, path) when a Profile line is labelled exactly as the question asks, else None.

    No model and no guessing: "Thai name: ..." answers "Thai name" and "What is your thai name?", never
    "Name". A value spanning many words (a paragraph) is left to the model.
    """
    key = field_key(question)
    if not key:
        return None
    for fact in for_vault(vault_root).facts():
        match = _LABELLED.match(fact.text) or _STATED.match(fact.text)
        if not match:
            continue
        value = match.group(2).replace("**", "").strip().rstrip(".").strip()
        if field_key(match.group(1)) == key and value and len(value) <= 120:
            return value, fact.path
    return None
