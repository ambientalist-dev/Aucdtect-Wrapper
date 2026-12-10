# Contributing

Thanks for considering a contribution.

## Before opening a pull request

1. Keep changes narrowly scoped and preserve existing audio conversion, STFT, report, and launcher protocols unless the change explicitly targets them.
2. Add or update a regression test for behavior changes.
3. Run the Python tests listed in `README.md` on Windows when possible. Tests that require FFmpeg/FFprobe need those tools available on `PATH` or in `tools\`.
4. Do not add external executable binaries, user audio, logs, personal configuration files, or build outputs to commits.
5. Update the relevant documentation and changelog for user-visible changes.

## Licensing contributions

By submitting a patch, you agree that your contribution may be distributed under the project license, GNU GPL-3.0-or-later. You retain copyright in your contribution; no separate copyright assignment is requested.

Third-party code must not be copied into the repository unless its license is compatible and its origin and license are documented.
