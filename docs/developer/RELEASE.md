# Releasing MethodCache

How to check, tag and publish a release. Releases go to nuget.org, and each one needs the maintainer's go-ahead.

## Before you tag

### The code

- [ ] `main` is green on the build servers ("MethodCache CI": Linux, Windows and macOS).
- [ ] No open issue is labelled as a bug that a user would hit in this release.
- [ ] The longer checks have run on the release commit (see [build/ci/README.md](../../build/ci/README.md)):
  - [ ] `PROPERTY_SECONDS=120 build/ci/linux.sh build properties`: the properties from fresh seeds, for longer.
  - [ ] `METHODCACHE_SOAK_SECONDS=1800 build/ci/linux.sh build soak`: 30 minutes under load.
  - [ ] `build/ci/linux.sh build mutation`: read the report, and add tests for surviving mutants in code that
    changed since the last release.
- [ ] The benchmarks still support the numbers in `README.md` and `docs/benchmarks.md`
  (`dotnet run -c Release --project benchmarks/MethodCache.Benchmarks -- readme --filter '*Hit'`, as
  [docs/benchmarks.md](../benchmarks.md) describes).

### The packages

- [ ] `build/ci/linux.sh build packages` (it packs them first): all ten packages install and work in a fresh app,
  with the supported .NET 10 SDK and runtime.
- [ ] The version is right for the change (`release.sh` sets it in `version.json`): a breaking change after 1.0
  needs a new major version.
- [ ] Each package's README (shown on the package page) matches what the package does.

### The public API

- [ ] Move every `PublicAPI.Unshipped.txt` entry to `PublicAPI.Shipped.txt` in each project.
- [ ] Move `src/MethodCache.Analyzers/AnalyzerReleases.Unshipped.md` to a new release section in
  `AnalyzerReleases.Shipped.md`.

### The docs

- [ ] `docs/security.md` still describes what the release does, and every threat in it has its test.
- [ ] `llms.txt` and `llms-full.txt` are current (`python3 .github/scripts/generate-llms.py` changes nothing).
- [ ] [CHANGELOG.md](../../CHANGELOG.md) has a heading for the new version, `## <version> (<date>)`, with these
  parts in this order, each only when it has entries:
  - `### Upgrading from <previous version>`: what a user must change, new build errors and warnings, and every key
    that is now written differently. For changed keys, say that instances on the two versions miss each other's
    entries during a rolling deploy, and that an invalidation by key reaches only the entries of its own version.
  - `### Added`, `### Changed`, `### Fixed` and `### Removed`.

## Tag the release

Run the release script from an up-to-date `main` with no uncommitted changes:

```bash
./release.sh 1.0.0                # Linux and macOS
.\release.ps1 -Version 1.0.0      # Windows
```

It checks that you are on `main` with a clean working tree, runs the tests (`--skip-tests` or `-SkipTests` skips
them), sets the version in `version.json` with `dotnet nbgv set-version`, commits and pushes that change, and creates
and pushes the tag `v<version>`. Run it without a version to see suggested version numbers.

To do the same by hand:

```bash
git checkout main
git pull
dotnet tool restore
dotnet nbgv set-version 1.0.0
git add version.json
git commit -m "Bump version to 1.0.0"
git push
git tag v1.0.0
git push origin v1.0.0
```

Use semantic versioning: a new major version for breaking changes, a minor version for new features and a patch
version for bug fixes.

Tags from before the first public release (v1.0.0–v1.2.3, 2025) were deleted on 2026-10-13; the first release is 1.0.0.

### From 1.0.0: signed tags and immutable releases

- Sign the tag: `git tag -s v1.0.0 -m "MethodCache 1.0.0"` with the maintainer's GPG or SSH signing key
  (`git config gpg.format ssh` and `user.signingkey` for an SSH key). The key must be added to the maintainer's GitHub
  account as a signing key, so GitHub shows the tag as Verified. `release.sh` and `release.ps1` create a plain tag:
  for 1.0.0 and later, tag by hand as shown above, with `-s`.
- Before publishing 1.0.0, turn on immutable releases in the repository settings (Settings, General, Releases). A
  published release's tag and assets then can't be changed or deleted, so check the release text before publishing
  it: create it as a draft (`gh release create ... --draft`), read it, then publish it.

## Publish it

1. **Wait for the Woodpecker main pipeline on the tagged commit.** It runs the required checks and
   stages the ten package and symbol pairs from the exact tested commit. Use the successful pipeline
   number for the release.
2. **Create and review a GitHub release draft for the existing tag.** Use the relevant
   [changelog](../../CHANGELOG.md) section as the notes.

   ```bash
   gh release create v1.0.0 --verify-tag --title "MethodCache 1.0.0" --notes-file notes.md --draft
   ```

3. **Dispatch NuGet publishing from Megatron after the maintainer approves the release.**
   Replace `123` with the successful Woodpecker pipeline number.

   ```bash
   build/ci/publish.sh v1.0.0 123
   ```

   The script checks the Woodpecker result, attaches its bundle to the reviewed draft and publishes
   the GitHub release before dispatching the workflow. The Actions read token can then download the
   asset. The workflow validates the tag, CI result and archive digests, then uses NuGet Trusted Publishing.
   It sends packages and symbols as separate requests so retrying can recover an incomplete symbol upload.
   An identical release asset can be reused on retry.
4. **Verify the ten packages** on NuGet.org after indexing, including version, `eoniclabs` ownership
   and portable PDB retrieval from the symbol server.

`./release.sh --status <version>` shows the tag, its `MethodCache CI` status and which packages
NuGet.org has indexed. `./release.sh --retry <version>` prints the publish command again.
`./release.sh --cleanup <version>` deletes the tag and reverts the version commit of a release
that published nothing. Once a package is on NuGet.org, the command refuses cleanup.

### Configure Trusted Publishing

Create a NuGet policy owned by `eoniclabs` for the `eoniclabs/MethodCache` GitHub repository,
workflow file `publish-nuget.yml` and environment `nuget-publish`. Select **Push new packages and
package versions** and `MethodCache*`. Restrict the GitHub environment to the `main` branch and
set its `NUGET_USER` variable to the NuGet profile that owns the policy. NuGet issues the job a
temporary API key through GitHub OIDC. Use `gh run list --workflow publish-nuget.yml` to find the
upload result, and `woodpecker-ci logs latest` for a failed build or missing archive.

## Using a pre-release build

Release candidates are on nuget.org like any release. Ask for the version explicitly, or allow pre-releases:

```bash
dotnet add package MethodCache --version 1.0.0-rc.20
```

GitHub Packages no longer has MethodCache packages. Remove a `nuget.pkg.github.com/eoniclabs` source you added
for them (`dotnet nuget remove source github-eoniclabs`).
