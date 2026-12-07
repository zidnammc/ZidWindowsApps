## What does this change?

## Why?

## How was it tested?

- [ ] Tested on Windows 10 / 11 (version: ___)
- [ ] `dotnet build -c Release` and `dotnet format --verify-no-changes` pass
- [ ] `tools/FluentReview <dir> services` passes (force kill, leftover and command-line fixtures)

## Checklist

- [ ] Destructive actions still ask for confirmation
- [ ] No files deleted outside user-chosen paths; registry, task and service removals are backed up first
- [ ] External tools are started with a full path and `ArgumentList` (no shell)
- [ ] Change is small and focused
