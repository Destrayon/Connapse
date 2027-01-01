# memory-meaning-1

**Sealed: don't tune memory search to this set.** It judges the optional meaning mode of `memory_recall` (CON-372) once.
It was written and committed, with its bar, before any code for that mode existed. The person who wrote it also built
the mode, which is weaker than the `memory-agent-sealed` sets; `memory-agent` is the set to tune on. Files are gzipped
for the same reason as those sets.

- **Built by** `python -I eval/tools/build_memory_agent.py eval/datasets/memory-meaning-1 --spec
  eval/tools/memory-meaning-1.spec.json.gz`, which checks each question's wording rule.
- **Facts** (`facts.jsonl.gz`, 233): a project manager's memory at the made-up ferry operator Marlowe Ferries. 83 are
  hand-written, 3 of them with an older value; 150 are filler about 30 made-up services.
- **Tasks** (`tasks.jsonl.gz`): find tasks only, all in the test split: 10 exact, 20 reworded, 12 indirect, 26 unlinked
  and 10 absent. The first four kinds mean the same as in `memory-agent`'s card, except **unlinked**: the question shares
  no word stem with any fact about the subject, so matching words cannot find it even through a fact that describes the
  subject.
