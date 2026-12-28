# ADR-169 A run's cost is compared with runs of its own model — amends ADR-168

Status: accepted (2026-12-28)

Context: ADR-168 compared runs within a product and blamed the size of the repo. That was the smaller part. Hours after it was
merged Codex hit its limit on household, eight planning and spec runs went to Opus, and the judge called them outliers again.
In the 7 days to 28 December the refiner's median was:

| | Codex | Opus |
| --- | --- | --- |
| ai-factory | $0.16 | $1.20 |
| household | $0.06 | $0.63 |

So the model makes 8 to 10 times the difference and the product 2 to 3 times. The fallback (ADR-085) is meant to happen, and the
judge must not call it friction.

Decision:
- A run is an outlier against the median of its stage on the same product and the same model.
- `min_runs` holds for that group. The finding, its fingerprint and `min_count` stay per stage.

Unchanged: `factor`, `min_count`, `min_runs`, the other detectors and every brake.

Consequences: a dear run on a model rarely used for its stage is not found until that model has `min_runs` runs there. What the
fallback costs in total shows in the panel's cost per role and is held by the daily limits, not by this detector.
