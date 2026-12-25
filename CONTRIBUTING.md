# Contributing to dwg-mcp

Contributions are welcome. This document covers the basics.

## Getting Started

1. Fork the repo and clone your fork. Requires Windows and the .NET 10 SDK.
2. Build: `dotnet build src/Bimwright.Dwg.sln -c Debug`
3. Run tests: `dotnet test tests/Bimwright.Dwg.Tests/Bimwright.Dwg.Tests.csproj`
   Run the host-free rewrite executor regressions with `dotnet test tests/Bimwright.Dwg.Rewriting.Tests/Bimwright.Dwg.Rewriting.Tests.csproj`.
   Run `pwsh -NoProfile -File scripts/check-public-tree.ps1` before opening a PR.
4. Toast window and animation changes: run the WPF harness on Windows, `dotnet run --project tests/Bimwright.Dwg.Toast.Tests`. It needs no AutoCAD. Add `-p:HarnessFramework=net48` to run it on .NET Framework 4.8, as AutoCAD 2022-2024 do, and `-- --own-thread` for only the checks of the toast's own thread.

## Plugin Development

The plugin requires AutoCAD 2024 for integration testing. Unit tests cover pure logic (clustering, rewriting, metrics) and run without AutoCAD.

Do not commit Autodesk DLLs. The plugin projects reference Autodesk's `AutoCAD.NET` NuGet packages at compile time only (`ExcludeAssets="runtime"`), so every AutoCAD year builds without a local install, and GitHub-hosted CI builds all six shells.

## Pull Requests

- Fork, create a feature branch, open a PR against `master`.
- Keep PRs focused — one logical change per PR.
- Include tests for new logic when feasible.
- Follow existing code style (C#, LangVersion=latest, consistent naming).

## Code Style

- Follow existing patterns in the codebase.
- Namespace: `Bimwright.Dwg.Server` (server), `Bimwright.Dwg.Plugin` (plugin/shared).
- One handler per file in `src/shared/Handlers/`.
- Pure logic (no AutoCAD dependency) goes in Clustering/, Rewriting/, Unicode/ for testability.
- Keep `ServerInstructions` within 2,048 UTF-8 bytes, each tool description within 4,096 characters/bytes, and each parameter description within 2,048 UTF-8 bytes. Tools that modify existing entities should point to `dwg_survey_change_impact` before editing.

## License

By contributing, you agree that your contributions will be licensed under the Apache License 2.0.
