# Cutting a release

1. Confirm CI on the release commit. Move the Unreleased entries in
   [CHANGELOG.md](../CHANGELOG.md) to a dated version heading. Use Conventional
   Commits so the workflow can group features, fixes, and breaking changes.
2. Push a fresh `vX.Y.Z-rc.N` tag on that commit. Let one release run finish
   before pushing another tag. Actions builds both native container architectures
   and cross-compiles the `phleet` CLI binaries (Linux/macOS/Windows), then
   publishes the image indexes, CLI binaries, source tarball, `SHA256SUMS`, and
   `image-digests.txt`. Do not reuse published tags.
3. On first publication, set each linked GHCR package's visibility to **Public**
   in its package settings; public repository visibility alone is not enough.
   Verify anonymous pulls on both architectures against the release index
   digests. An RC must not move `:latest`.
4. Run the installer below, then `phleet init --version vX.Y.Z-rc.N`, authenticate
   a provider with `phleet auth <provider>`, and provision a Co-CTO agent via
   the dashboard wizard. Check `phleet upgrade` preserves the state directory.
   A failed check is not a pass.
5. Push the stable `vX.Y.Z` tag on the qualified commit. Verify the release
   assets and `:latest` indexes. Only the newest published stable version
   moves `:latest`, and only after its GitHub Release exists (job
   `promote-latest`, from the release's `image-digests.txt`; if it fails,
   re-run that job alone). Installations use exact tags instead.

```bash
curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash -s -- --version v0.1.0-rc.1
phleet init --version v0.1.0-rc.1
```

The checksum detects wrong or corrupt source assets. It does not authenticate
a compromised publisher; the bootstrap and release assets are trusted from
this public repository. A full cold-host install still needs a working share
store ([#399](https://github.com/anurmatov/phleet/issues/399)). Publishing images
does not migrate existing storage.

Use standard public GitHub-hosted runners and public GHCR packages. No paid
builder or private deployment workflow is needed.
