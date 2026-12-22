# ADR-147 A rule the answer meets is no error — amends ADR-130, ADR-131

Status: accepted (2026-12-22)

Context: the review schema says an approval may hold no `blocker` or `major` finding, as `not` over `contains`. For an
approval without one, the validator listed the inside of that `not` ("should contain at least 1 matching items") as errors.
The same happened with `anyOf`: a `risk_raise` of null is allowed, and was listed as "should be string".
That did harm in two ways:
- ADR-131 lets text pass a little over its limit when nothing else is wrong. With these lines left over, something
  always seemed wrong, so such an approval was rejected and the whole review ran again. On 2026-12-22 one of three runs
  of an answer key ended without an output only because of this.
- With a real error, the retry note asked for things no rule wants, such as a blocking finding in an approval.

Decision: the validator reads the result as a tree and lists nothing from under a rule that holds: a valid node, an `if`,
the inside of a `not`, and the branches of an `anyOf` or `oneOf` that another branch met. A `not` that is broken is still
an error of its own.

Consequences: no schema changes and no answer that breaks a rule passes. Fewer stages run twice.
