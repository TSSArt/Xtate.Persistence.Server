---
applyTo: "src/**/*.cs"
---

# C# source instructions

## Style and compatibility

- Follow `.editorconfig`: tabs, nullable annotations, analyzer rules, using order, and existing naming conventions.
- Match the AGPL header and current style in adjacent source files.
- Preserve both target frameworks: use no API that only .NET 11 has.

## Architecture

- Use the container of ASP.NET Core with constructor injection, and `ILogger<T>` with `[LoggerMessage]`.
- Leave every decision about access to the events. Refuse the call when there is no answer.
- Keep SQL in `Data`, gRPC in `Endpoints`, and the rules of a check point in `Storages`.
- Log a refused call, a failed handler and a loss of data, each with an event id of its own. Never log a token or the content of a pair.

## Generated and dependency files

- Keep dependency versions in `Directory.Packages.props` and omit versions from `PackageReference` items.
- Do not edit generated build-property files or build output.

## Verification

- Add focused tests for behavior changes, including error paths when relevant.
- Build both targets.
