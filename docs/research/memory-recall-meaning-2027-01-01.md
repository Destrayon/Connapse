# CON-372, recall by meaning: results

**Date:** 2027-01-01
**Result:** the search, privacy and speed bars in `eval/pass-bars.md` ("Recall by meaning") hold. The agent check
("Agents are not made worse") needs a signed-in Claude Code and is reported in the pull request.

**Disclosure:** the same author wrote the question set and the mode. The set and the bar were committed first (943b130),
the mode was tuned on `memory-agent` only, and `memory-meaning-1` was scored once. It is now spent.

Runs: `memory-agent --dataset <set> --arm retrieval --recall-mode <default|meaning>`, limit 10, `nomic-embed-text`
through Ollama. Results: `eval/baselines/<set>-recall-{default,meaning}-2027-01-01.json`. P values are two-sided paired
permutation tests by question, 20,000 resamples.

## The new set, `memory-meaning-1`

| Kind | Questions | Default hit@1, hit@10 | Meaning hit@1, hit@10 |
|---|---|---|---|
| exact | 10 | 1.00, 1.00 | 1.00, 1.00 |
| reworded | 20 | 0.25, 1.00 | 0.80, 1.00 |
| indirect | 12 | 0.00, 0.92 | 0.00, 1.00 |
| unlinked (no word in common) | 26 | 0.00, 0.00 | 0.54, 0.88 |
| **hard, pooled** | 58 | 0.09, 0.53 | 0.52, 0.95 |

An absent question returns something for all 10 by meaning, and for 9 of 10 by default. A result by meaning therefore
doesn't show that the answer is stored, and the tool's description says so.

## Every set, hard questions

| Set | hit@10 default | hit@10 meaning | MRR@10 default | MRR@10 meaning |
|---|---|---|---|---|
| `memory-agent` (tuned on) | 0.696 | 0.929 | 0.231 | 0.665 |
| `memory-agent-sealed-1` | 0.817 | 0.867 | 0.222 | 0.587 |
| `memory-agent-sealed-2` | 0.767 | 0.900 | 0.218 | 0.621 |
| `memory-agent-sealed-3` | 0.700 | 0.850 | 0.268 | 0.621 |
| `memory-meaning-1` | 0.534 | 0.948 | 0.236 | 0.683 |

The mode loses some questions that words find: 2, 3, 3 and 5 of the hard questions on the first four sets leave the
first 10 (0 on the new one). That is why it is an option and not the default.

## Bars

| Bar | Result | |
|---|---|---|
| 1. Hard hit@10 at least 0.85 and +0.15 | pass | 0.948, +0.414, p < 0.0001 |
| 2. Hard MRR@10 higher | pass | 0.236 to 0.683, p < 0.0001 |
| 3. Exact questions | pass | hit@10 1.00, hit@1 1.00 in both |
| 4. Not below the default on four older sets | pass | table above |
| 5. Default unchanged | pass | every question's rank is the same before and after, all five sets |
| 6. Recall p95 under 300 ms, question's embedding cached | pass | 96 ms here; 123 ms on 5,000 facts (`MemoryMeaningGateTests`) |
| 7. Leaks | pass | `MemoryLeakTests` and `MemoryMeaningTests` |

## After the code review

The first version (a5e0c7f) weighed the question's words over every fact in the space, so facts a caller can't see could
move the order of those it can. The words are now weighed over the visible facts alone. Scored again on all five sets, one
question changed rank (`find-i06` on sealed-3, from 8 to 7), because ended facts are no longer counted either. The default
recall did not change. The stored results are from this version. The default recall still weighs words over every fact, as
it did before this change.

## How it ranks

A fact is embedded as a sentence, "`{subject}`'s `{attribute}` is `{value}`". Its score is its closeness to the question,
plus half that of its subject's closest fact, plus a quarter for the best word match. On `memory-agent`, five settings of
the two weights were tried:

| Words | Subject | hit@10 | MRR@10 |
|---|---|---|---|
| 0.25 | 1 | 0.893 | 0.672 |
| 0.5 | 1 | 0.911 | 0.622 |
| 0.8 | 1 | 0.946 | 0.623 |
| **0.25** | **0.5** | **0.929** | **0.665** |
| 0.5 | 0.5 | 0.929 | 0.621 |

## Limits

- One embedding model was measured. Another model needs its own run.
- Every visible fact is compared, without an index. That is fast at 5,000 facts and grows with the space.
