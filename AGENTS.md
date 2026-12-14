# Repository guidelines

Use the .NET 10 SDK from the repository root. The library is in `src/ManagedWasapi` and the NUnit suite is in `tests/ManagedWasapi.Tests`.

Run `./make.ps1 build`, `./make.ps1 test`, and `./make.ps1 format --verify-no-changes`. The same actions work through `./make.sh` and GNU Make. Run `dotnet restore ManagedWasapi.slnx --locked-mode` before release verification.

Use four spaces, file-scoped namespaces, PascalCase for public members, and camelCase for locals and private fields. Document all public APIs in XML. Keep COM ownership on the render thread and keep blocking I/O and allocations out of render callbacks.

Use scripted streams for deterministic output tests. Tests that open an actual endpoint belong in nonparallel NUnit fixtures with the `Hardware` category. Coordinate asynchronous tests with signals and bounded waits.

Keep the project dependency-free at runtime. See [publishing](docs/publishing.md) for the release workflow.
