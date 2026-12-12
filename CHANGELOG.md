# Changelog

Keep operator-facing changes under **Unreleased**. Before cutting a release,
move its entries to a heading such as `## [0.1.0] - YYYY-MM-DD`. Record upgrade
actions and breaking changes here; GitHub Release notes are generated from
Conventional Commits in the tagged history.

## Unreleased

- Package the public stack as versioned amd64 and arm64 images. The installer
  and upgrader verify the tagged source archive and pull matching images by
  default; use `--build` to build locally.
