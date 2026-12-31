---
applyTo: "test/**/*.cs"
---

# Test source instructions

## Test style

- Use MSTest attributes and the assertion style already used by nearby tests.
- Keep tests focused, deterministic, independent, and safe under parallel execution.
- Take the server from `TestServer` and a schema from `TestDatabase`: each test has its own and drops it.
- `TestAccess` answers the events. Never wait for time: move the clock of the server, or let an event of `TestAccess` happen.

## Coverage

- Cover what a host sees: the status, the owner address, the pairs and the id of the check point.
- Cover the application that gives no answer, a wrong one or an exception.

## Verification

- Run the narrowest matching test on one framework first, then both frameworks.
