# Releasing

How VelQuery packages reach nuget.org. Releases are cut from `main` by pushing a version tag; the
[release workflow](../.github/workflows/release.yml) does the rest. Nothing is ever published from a laptop.

## What is released

`VelQuery.Abstractions`, `VelQuery.Core`, `VelQuery.SqlServer` and `VelQuery.PostgreSQL`, all at the same version.
The other packages (MySQL, SQLite, MongoDB, CLI) are added to `PACKAGES` in `release.yml` when they meet the same bar.

## Release bar (per provider)

A provider is released only when all of these hold (PRD §22 Gate D, scoped to that provider):

1. Its integration suite passes **in CI** on the supported server (SQL Server 2022 x64, PostgreSQL 17) — the
   [database-support](database-support.md) status is **Verified**.
2. Its [production guide](providers/) documents settings, authentication, errors and retries, and known limits.
3. [provider-compatibility.md](provider-compatibility.md) lists every claim with the test that proves it.
4. `tests/PackageConsumer` builds from the packed packages.
5. `CHANGELOG.md` has a section for the version.

## One-time setup

1. **nuget.org**: sign in, reserve the `VelQuery` ID prefix (Account → ID prefix reservation request), and add a
   **Trusted Publishing** policy for repository `it-nilesh/velquery`, workflow `release.yml`, environment `nuget`.
2. **GitHub → Settings → Secrets and variables → Actions**: secret `NUGET_USER` = your nuget.org profile name.
3. **GitHub → Settings → Environments**: create `nuget` with yourself as a required reviewer.
4. **GitHub → Settings → Branches**: protect `main` (require the `ci` checks, no force pushes).

## Cutting a release

```bash
# 1. On main, with CI green: rename the changelog section and commit.
#    "## [Unreleased] — 0.1.0-alpha"  ->  "## [0.1.0-alpha] — 2026-12-20"
git commit -am "Release 0.1.0-alpha"
git push origin main

# 2. Tag the same commit and push the tag.
git tag -a v0.1.0-alpha -m "VelQuery 0.1.0-alpha"
git push origin v0.1.0-alpha
```

The workflow then:

1. Checks the tag is `v<semver>` and that `CHANGELOG.md` has `## [<version>]`.
2. Restores in locked mode, builds with warnings as errors, checks for vulnerable packages, runs every test suite
   (SQL Server 2022 and PostgreSQL 17 in containers) and packs the released packages with the tag's version.
3. Builds `tests/PackageConsumer` from those packages.
4. Waits for approval on the `nuget` environment.
5. Attests build provenance (`gh attestation verify <file.nupkg> --repo it-nilesh/velquery`), pushes packages and
   symbols with a short-lived trusted-publishing key, and creates the GitHub release.

Pre-release tags (`-alpha`, `-preview.1`, `-rc.1`) publish as pre-release packages. Until 1.0, minor versions may
break the API (see the changelog); after 1.0, set `PackageValidationBaselineVersion` in `Directory.Build.props` to the
last release so pack fails on unintended breaking changes.

## If something goes wrong

- A failed run publishes nothing; fix on `main`, delete the tag (`git push origin :refs/tags/v…`) and tag again.
- A bad package on nuget.org cannot be deleted, only **unlisted**; publish a fixed patch version instead.
