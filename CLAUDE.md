# Easel: notes for agents

A Windows image editor in C# and WPF on .NET 10. "How it's built" in `README.md` explains the code layout and the undo, selection and rendering design. Read it before changing `src/Easel/Core`.

## Build and test
- Everything: `.\build.ps1`. It runs the engine tests, then builds the app and its installer into `dist\`. It doesn't install anything.
- If `dotnet` isn't found, use the copy in `.tools\dotnet\dotnet.exe`.
- Engine tests only: `dotnet run --project tests\Easel.SelfTest -c Release`
- After changing the app, use the `verify` skill in `.claude/skills/verify`. It runs the engine tests, then opens the real window, tries every tool, dialog and menu, and saves screenshots. Look at them, because the checks can't tell whether everything lines up and is easy to read.

## Keep these as they are
- Never change a layer's pixels in place. Get a fresh copy first with `Layer.Mutable()`, `CoverRect()` or `PrepareForPaint()`. Undo steps share the same pixels, so editing them directly corrupts the undo history.
- `.ppee` files are people's saved projects. Files saved by older versions must still open, so ask before changing the format.
- `UI/AppStyle.cs` and `UI/AppStyle.xaml` are copies from the `app-style` skill. Change the master copy, then replace these.

## Releasing
- Release only when asked.
- The version is written in several places, and nothing checks that they match. Search for the old number and update them all: `build.ps1`, `release.yml`, `README.md`, `Easel.csproj`, `Setup.csproj`, both manifests and `UI/Controls.cs`.
- Pushing a `v*` tag builds and publishes the release.
- GitHub won't merge into `main` until the `release` check passes. On a pull request that check only builds and tests; it doesn't publish.
