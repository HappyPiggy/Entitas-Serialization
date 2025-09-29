# Repository Guidelines

## Project Structure & Modules
- `src/`: Core and Unity modules (`Entitas`, `Entitas.Unity`, `Entitas.Unity.Editor`, generator attributes).
- `gen/`: Roslyn source generators used at compile time.
- `tests/`: xUnit test projects for core, generators, and Unity.
- `benchmarks/`: Micro benchmarks (`Entitas.Benchmarks`).
- `samples/Unity`: Example Unity project (Unity 2021.3.x).
- `unity/`: Unity reference submodule used for CI builds.

## Build, Test, Develop
- Build all: `dotnet build Entitas.sln -c Release`
- If Unity assemblies are not auto-detected, pass paths:
  `dotnet build -c Release -p:UnityEditor=/path/to/UnityEditor.dll -p:UnityEngine=/path/to/UnityEngine.dll`
- Run tests with coverage: `dotnet test -c Release --collect:"XPlat Code Coverage"`
- Pack NuGet: `dotnet pack -c Release -o dist/NuGet`
- Run benchmarks: `dotnet run -c Release --project benchmarks/Entitas.Benchmarks`

## Coding Style & Naming
- `.editorconfig`: UTF-8, LF, 4-space indent (C#), 2-space for `*.csproj`, trim trailing whitespace, final newline.
- C#: PascalCase types/methods, camelCase locals/parameters. Use suffixes: `*Component`, `*System`, `*Context`, `*Entity`.
- One type per file; keep APIs `public` only when required.

## Testing Guidelines
- Frameworks: xUnit + FluentAssertions; coverage via coverlet (CI generates HTML and lcov).
- Location: place tests in `tests/**` with file names ending `*Tests.cs`.
- Prefer `[Fact]` for units, `[Theory]` for data-driven; assert behavior, not implementation.
- Aim for high coverage on context, entity, group, matcher, and generator paths.

## Commits & Pull Requests
- Branching: use feature branches (git-flow optional), e.g. `feature/#123-describe-change`.
- Commits: short imperative subject, explain why in body, reference issues (`Fixes #123`).
- PRs: clear description, breaking-changes note, linked issues, tests added/updated, CI green.

## Unity & Environment Notes
- Unity refs resolve via `Unity3D.props`. If needed, install via Unity Hub and point to 2021.3.x:
  Windows: `C:/Program Files/Unity/Hub/Editor/2021.3.0f1/Editor/Data/Managed/`
- No secrets required; do not commit build outputs; follow `.gitignore`.
