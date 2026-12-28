# ADR-168 A run's cost is compared with its own product's runs — amends ADR-057

Status: accepted (2026-12-28)

Context: `cost_outlier` compared a run with the median of its stage over every product. A stage reads the repo, so its cost
follows the repo's size: on 28 December the refiner's median was $0.83 on ai-factory and $0.05 on household. Together the median
was $0.19, so 12 ordinary ai-factory runs were "outliers", and the spec critic had 9 more. Every new, small product would
bring this back.

Decision:
- A run is an outlier against the median of its stage on the same product, `factor` times over.
- `min_runs` holds per product: with fewer runs of a stage a product has no usual cost yet, and none of its runs is judged.
- There is still one finding and one fingerprint per stage, over every product, so `min_count` and closed issues work as before.
  The explanation names each product's median.

Rejected:
- A higher `factor`: it would hide real outliers on every product.

Unchanged: `factor`, `min_count`, `min_runs`, the other detectors and every brake.

Consequences: a product all of whose runs are dear is not found here. The day's cost limits still hold, and a rise over time is
`use_growth`'s (ADR-146).
