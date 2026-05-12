Standard JS benchmark sources used by the B4 benchmark harness.

Sources:

- `octane/`: selected Octane benchmark files from `chromium/octane` commit
  `570ad1ccfe86e3eecba0636c8f932ac08edec517`.
- `sunspider/`: selected SunSpider 1.0.2 benchmark files from WebKit commit
  `70445421ecbf658f1036527ccfb3713942494e1f`.

The harness in `scripts/bench_b4_standard_js.py` wraps these sources in a
small deterministic runner. It does not use Octane's callback runner because
that currently trips an unrelated B4 method-call argument issue; the benchmark
bodies and setup/teardown functions are still the upstream sources.
