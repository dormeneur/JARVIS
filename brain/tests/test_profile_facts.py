"""Profile facts: questions about the user find the one line that answers them; people get their own files."""
from pathlib import Path

import pytest

from app.services import people, profile_facts
from app.services.profile_facts import ProfileFacts, as_blocks, parse_facts, pinned_blocks


def _vault(tmp_path: Path) -> Path:
    profile = tmp_path / "Profile"
    (profile / "people").mkdir(parents=True)
    (profile / "forms" / "Job").mkdir(parents=True)
    (profile / "about.md").write_text(
        "---\ntags: [me]\n---\n## About\n- Full name: Arun Test\n- Thai name: อรุณ\n- Date of birth: 1 May 2000\n- Lives in Bangkok\n",
        encoding="utf-8",
    )
    (profile / "skills.md").write_text("# Skills\n- Speaks English, Hindi and Thai\n- Writes Python\n", encoding="utf-8")
    (profile / "work.md").write_text("# Work\n- Software engineer at Acme\n- Previously an intern at Initech\n", encoding="utf-8")
    (profile / "hunches.md").write_text("- Maybe the user's Thai name is something else\n", encoding="utf-8")
    (profile / "forms" / "Job" / "answers.md").write_text("- Thai name: wrong\n", encoding="utf-8")
    (profile / "people" / "mother.md").write_text("# People / Mother\n\n- My mom's name is Sunita\n", encoding="utf-8")
    return tmp_path


def test_parse_keeps_headings_and_drops_front_matter_and_markers():
    facts = parse_facts("Profile/a.md", "---\nx: 1\n---\n# A\n- [ ] one\n1. two\n\n<!-- hidden -->\nthree\n")
    assert [(f.heading, f.text) for f in facts] == [("A", "one"), ("A", "two"), ("A", "three")]


def test_guesses_and_form_answers_are_not_facts(tmp_path):
    paths = {f.path for f in ProfileFacts(_vault(tmp_path)).facts()}
    assert "Profile/hunches.md" not in paths and not any("forms" in p for p in paths)
    assert "Profile/people/mother.md" in paths


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "question, expected",
    [
        ("what is my thai name", "Thai name"),
        ("look into the about me pages and let me know what my thai name is", "Thai name"),
        ("when is my birthday", "Date of birth"),
        ("where do I live", "Lives in Bangkok"),
        ("what languages do I speak", "Speaks English"),
        ("what's my mom's name", "Sunita"),
        ("where do I work", "Software engineer"),
    ],
)
async def test_keyword_lane_finds_the_line_without_ollama(tmp_path, question, expected):
    facts = await ProfileFacts(_vault(tmp_path)).relevant(question, embedder=None)
    assert facts and expected in facts[0].text


class _Embedder:
    """Fake vectors: one axis per word, so meaning is word overlap; counts what gets embedded."""

    def __init__(self):
        self.embedded = 0

    def document_input(self, text):
        return text

    @staticmethod
    def _vec(text):
        words = ["thai", "name", "birth", "bangkok", "python", "sunita", "acme"]
        low = text.casefold()
        return [1.0 if w in low else 0.0 for w in words] + [0.1]

    async def embed_batch(self, texts):
        self.embedded += len(texts)
        return [self._vec(t) for t in texts]

    async def embed_query(self, text):
        return self._vec(text)


@pytest.mark.asyncio
async def test_fact_vectors_are_cached_and_only_new_lines_embedded(tmp_path):
    vault = _vault(tmp_path)
    store, embedder = ProfileFacts(vault), _Embedder()
    await store.relevant("what is my thai name", embedder)
    first = embedder.embedded
    await store.relevant("where do I live", embedder)
    assert embedder.embedded == first  # nothing changed, nothing re-embedded
    with (vault / "Profile" / "about.md").open("a", encoding="utf-8") as f:
        f.write("- Favourite food: khao soi\n")
    await store.relevant("what is my favourite food", embedder)
    assert embedder.embedded == first + 1


@pytest.mark.asyncio
async def test_pinned_blocks_only_for_questions_about_the_user(tmp_path):
    vault = _vault(tmp_path)
    profile_facts._instances.clear()
    assert await pinned_blocks("summarise the lecture on memory", vault) == []
    blocks = await pinned_blocks("what is my thai name", vault)
    assert blocks[0][0] == "Profile/about.md" and "Thai name" in blocks[0][1]
    whole = await pinned_blocks("tell me everything about me", vault)
    assert {path for path, _ in whole} >= {"Profile/about.md", "Profile/skills.md", "Profile/work.md"}


def test_blocks_respect_the_budget(tmp_path):
    facts = ProfileFacts(_vault(tmp_path)).facts()
    blocks = as_blocks(facts, budget_chars=40)
    assert sum(len(text) for _, text in blocks) < 80


@pytest.mark.parametrize(
    "fact, path",
    [
        ("my mom's name is Sunita", "Profile/people/mother.md"),
        ("My mother loves gardening", "Profile/people/mother.md"),
        ("my dad works at a bank", "Profile/people/father.md"),
        ("my best friend lives in Pune", "Profile/people/best-friend.md"),
        ("my friend Rahul plays cricket", "Profile/people/rahul.md"),
        ("my younger sister is called Anya", "Profile/people/anya.md"),
        ("my sister studies law", "Profile/people/sister.md"),
        ("I like hiking", None),
        ("my favourite colour is blue", None),
    ],
)
def test_people_get_their_own_file(tmp_path, fact, path):
    assert people.person_file(fact, _vault(tmp_path)) == path


def test_a_known_name_finds_its_person(tmp_path):
    vault = _vault(tmp_path)
    assert people.person_file("Sunita called today", vault) == "Profile/people/mother.md"
    (vault / "Profile" / "people" / "rahul.md").write_text("# Rahul\n- plays cricket\n", encoding="utf-8")
    assert people.person_file("Rahul moved to Delhi", vault) == "Profile/people/rahul.md"
    assert people.person_file("my friend Rahul got married", vault) == "Profile/people/rahul.md"


@pytest.mark.asyncio
async def test_placing_a_person_fact_needs_no_model(tmp_path, monkeypatch):
    from app.config import settings
    from app.services import profile_place

    monkeypatch.setattr(settings, "vault_path", str(_vault(tmp_path)))

    class Down:
        async def chat_json(self, *a, **k):
            raise AssertionError("the model must not be asked")

    assert await profile_place.place("my mom's name is Sunita", client=Down()) == "Profile/people/mother.md"


@pytest.mark.parametrize(
    "question, expected",
    [("Thai name", "อรุณ"), ("What is your Thai name?", "อรุณ"), ("Date of birth", "1 May 2000"), ("Name", None), ("Nickname", None)],
)
def test_labelled_lines_answer_form_fields_without_a_model(tmp_path, question, expected):
    profile_facts._instances.clear()
    found = profile_facts.labelled_answer(question, _vault(tmp_path))
    assert (found[0] if found else None) == expected


def test_a_sentence_stating_a_field_answers_it(tmp_path):
    vault = _vault(tmp_path)
    (vault / "Profile" / "people" / "family.md").write_text("# Family\n- My nickname is Aru\n", encoding="utf-8")
    profile_facts._instances.clear()
    assert profile_facts.labelled_answer("Nickname", vault) == ("Aru", "Profile/people/family.md")
