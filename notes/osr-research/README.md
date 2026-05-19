# OSR Research Notes

Purpose: collect external OSR/deoptimization/CPS research and turn it into an architecture plan for reducing Baseline V3 async/try/finally OSR complexity.

Current problem:

- Rejected statement `await` inside `try/finally` or `try/catch` cannot be repaired by injecting a throw into the selected fulfilled await continuation.
- The selected Linearity `AwaitResume` body is fulfilled-only; the rejected control driver lives in surrounding lowered catch/finally machinery.
- Runtime bridges are passing current tests but are accumulating semantic cases.

Research questions:

- How do production VMs represent OSR/deoptimization state without encoding every source syntax case?
- Where should exception/finally/async control semantics live: baseline snapshot descriptors, optimized IR, CPS continuation metadata, or runtime handlers?
- Can B3 grow a small structured control-state IR that meets CPS halfway, without becoming a second compiler?
- What is the minimal model that treats `await` as a suspension boundary and `try/finally` as structured control state instead of special cases?

Files:

- `bibliography.md`: sources, links, saved artifact paths.
- `summaries.md`: paper/source summaries and takeaways.
- `architecture-options.md`: candidate designs and recommendation.
- `papers/`: downloaded PDFs or source artifacts when accessible.
