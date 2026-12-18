# `make check` is what agents run before opening a PR (models.yml `check`). It runs what CI runs
# (.github/workflows/ci.yml); CI stays the required check.
.PHONY: check shellcheck scripts restore format build test

check: shellcheck scripts restore format build test

# CI runs shellcheck on every script; a machine without it says so and goes on (CI still runs it).
shellcheck:
	@if command -v shellcheck >/dev/null 2>&1; then shellcheck -x scripts/*.sh tests/scripts/*.sh; \
	else echo "shellcheck not installed here: CI runs it"; fi

scripts:
	bash tests/scripts/run.sh

restore:
	dotnet restore --locked-mode

format:
	dotnet format --verify-no-changes --no-restore

build:
	dotnet build --no-restore -warnaserror

test:
	dotnet test --no-build
