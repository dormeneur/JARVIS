"""People in the user's life, one file each: Profile/people/<who>.md.

"My mom's name is Sunita" and, later, "Sunita loves gardening" both belong in Profile/people/mother.md,
so each person's file grows as the user talks about them (and shows as its own node on About me).
This is a pattern, not a model: it works with Ollama down, and the same sentence always lands in the
same file.

- A relation ("my mom", "my best friend", "my boss") names the file after the relation, because
  that is how the user refers to them and it never changes: mother.md, best-friend.md, boss.md.
- "My friend Rahul" / "my colleague Priya" names it after the person: rahul.md, priya.md
  (friends and colleagues come many at a time).
- A name already on file (a person file's own name, or "name is X" / "Name: X" written inside one)
  sends the fact to that person, so "Sunita called today" finds mother.md.
"""
from __future__ import annotations

import re
from pathlib import Path
from typing import Dict, List, Optional

PEOPLE_DIR = "Profile/people"
SHARED_FILES = {"family.md"}  # an older catch-all: never taken for one person

# What the user says -> the file's stem. One person per relation.
RELATIONS: Dict[str, str] = {
    "mom": "mother", "mum": "mother", "mother": "mother", "mommy": "mother", "mummy": "mother", "mama": "mother", "ma": "mother",
    "dad": "father", "father": "father", "papa": "father", "daddy": "father", "pa": "father",
    "wife": "wife", "husband": "husband", "partner": "partner", "spouse": "spouse",
    "girlfriend": "girlfriend", "boyfriend": "boyfriend", "fiance": "fiance", "fiancee": "fiancee",
    "grandmother": "grandmother", "grandma": "grandmother", "granny": "grandmother", "nani": "nani", "dadi": "dadi",
    "grandfather": "grandfather", "grandpa": "grandfather", "nana": "nana", "dada": "dada",
    "boss": "boss", "manager": "manager", "mentor": "mentor", "landlord": "landlord", "doctor": "doctor",
    "roommate": "roommate", "flatmate": "roommate",
    "best friend": "best-friend", "bestie": "best-friend",
}
# Relations with many people: the file is the person's name when one follows ("my sister Anya").
MANY: Dict[str, str] = {
    "sister": "sister", "brother": "brother", "sibling": "sibling", "son": "son", "daughter": "daughter",
    "cousin": "cousin", "uncle": "uncle", "aunt": "aunt", "aunty": "aunt", "auntie": "aunt",
    "niece": "niece", "nephew": "nephew", "friend": "friend", "colleague": "colleague",
    "coworker": "colleague", "co-worker": "colleague", "teammate": "colleague", "classmate": "classmate",
    "teacher": "teacher", "professor": "professor", "neighbour": "neighbour", "neighbor": "neighbour",
}

_WORDS = sorted({**RELATIONS, **MANY}, key=len, reverse=True)
_RELATION = re.compile(r"\bmy\s+(?:(?:older|elder|younger|little|big|baby|step|late)\s+)?(" + "|".join(map(re.escape, _WORDS)) + r")(?:'s|’s|s)?\b", re.I)
# A capitalised name right after the relation: "my friend Rahul", "my sister, Anya,".
_NAME_AFTER = re.compile(r"^[\s,:-]*(?:named\s+|called\s+)?([A-Z][\w'-]{1,30})")
_NAME_IN_FILE = re.compile(r"(?:\bname\s*(?:is|:)\s*|\bcalled\s+)([A-Z][\w'-]{1,30})", re.I)
_NOT_NAMES = {"I", "He", "She", "They", "We", "It", "The", "A", "An", "Is", "Was", "And", "But", "My", "His", "Her"}


def _slug(text: str) -> str:
    slug = re.sub(r"[^a-z0-9]+", "-", text.casefold()).strip("-")
    return slug[:40].strip("-")


def known_people(vault_root) -> Dict[str, str]:
    """Name (as written) -> person file, from the people folder: each file's stem and names written inside it."""
    folder = Path(vault_root) / PEOPLE_DIR
    found: Dict[str, str] = {}
    if not folder.is_dir():
        return found
    for file in sorted(folder.glob("*.md")):
        if file.name in SHARED_FILES:
            continue
        path = f"{PEOPLE_DIR}/{file.name}"
        if file.stem not in RELATIONS.values() and file.stem not in MANY.values():
            found[file.stem.replace("-", " ")] = path  # a person named file: rahul.md
        try:
            text = file.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        for name in _NAME_IN_FILE.findall(text):
            if name not in _NOT_NAMES:
                found.setdefault(name.casefold(), path)
    return found


def person_file(fact: str, vault_root) -> Optional[str]:
    """The person file a fact is about, or None when it isn't about someone in the user's life."""
    text = fact or ""
    match = _RELATION.search(text)
    if match:
        said = match.group(1).casefold()
        if said in RELATIONS:
            return f"{PEOPLE_DIR}/{RELATIONS[said]}.md"
        after = _NAME_AFTER.match(text[match.end():])
        name = after.group(1) if after and after.group(1) not in _NOT_NAMES else None
        if name is None:
            named = _NAME_IN_FILE.search(text[match.end():])
            name = named.group(1) if named and named.group(1) not in _NOT_NAMES else None
        if name and name.casefold() in (known := known_people(vault_root)):
            return known[name.casefold()]
        return f"{PEOPLE_DIR}/{_slug(name) or MANY[said]}.md" if name else f"{PEOPLE_DIR}/{MANY[said]}.md"

    # No relation word: a name we already know ("Sunita loves gardening").
    known = known_people(vault_root)
    for word in re.findall(r"\b[A-Z][\w'-]{1,30}\b", text):
        if word not in _NOT_NAMES and word.casefold() in known:
            return known[word.casefold()]
    return None


def people_files(vault_root) -> List[str]:
    folder = Path(vault_root) / PEOPLE_DIR
    return sorted(f"{PEOPLE_DIR}/{p.name}" for p in folder.glob("*.md")) if folder.is_dir() else []
