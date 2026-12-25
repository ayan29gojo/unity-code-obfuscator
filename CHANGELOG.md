# Changelog

All notable changes to this package are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.0.0/), and the project
adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [5.1.0] — 2026-12-25

### Added
- **Readable aliases for what reaches Firebase / analytics.** Event, parameter and user-property names, the classes,
  enums and object names that are sent, and members with a sensitive name (coins, purchase, premium, token, ads …) get
  an alias that keeps the meaning: `level_complete` → `stage_finish`, `ShopPanel` → `StoreBoard`.
- The scan traces analytics calls through your own wrappers, constants, dictionaries, interpolated names,
  `GetType().Name`, `nameof` and enum `ToString()`. Names also used as a lookup key are kept and listed for review.
- Google AdMob event, parameter, callback and ad-format names are always kept exactly as in Google's docs, also when they
  are put together at runtime (`"ad_" + kind`).
- With Crashlytics in the project every class gets a readable alias (can be turned off).
- `analytics_legend.csv` in each report: alias → original. `ProjectSettings/CodeObfuscator.aliases.json` keeps
  aliases the same from build to build — commit it.
- Window section *Analytics & sensitive names*: toggles, scope, own vocabulary, extra sensitive words, extra analytics calls.

### Changed
- Sent and sensitive members are renamed even when *Fields* / *Methods* are off.
- Settings and review list share one scroll view; settings fold away after a scan.

### Fixed
- `[SerializeField] int coins;` (no access modifier) got no `[FormerlySerializedAs]` and lost its inspector value.
- `public int a, b;` lost the inspector values of all but one field; such fields now keep their names.
- UnityEvent bindings stored as prefab overrides, and to property setters, did not follow a method rename.
- Fields of types that are only written with `ToJson`, stored by a binary / XML / ES3 serializer or mapped by Firestore
  are treated as data-bound; so are several fields on one line.
- The brand sweep skipped names listed under a category that is off.

## [5.0.0] — 2026-10-22

First public release as **Code Obfuscator**.

### Added
- Per-project JSON profile (`ProjectSettings/CodeObfuscator.profile.json`): every category toggle, safety limit,
  brand pair and custom rule. Export / Import so a tuned setup seeds the next project. Presets Standard /
  Conservative / Aggressive.
- Headless entry point `CodeObfuscator.ObfBatch.Run` (`-obfAction scan|apply|verify|restore`) for CI.
- Pre-build gate (`IPreprocessBuildWithReport`) that refuses a player build until the project is obfuscated.
- Auto-detection of SDK / third-party folders (never touched); extensible from the profile.
- Incremental journal + one-click **Restore last backup** that survives an editor crash.
- Own-code markers are now profile-driven (`reconstructionMarkers`); nothing project-specific is built in.

### Notes
- This is the first release extracted into a standalone, reusable package. Earlier internal revisions
  (the staged pipeline, the runtime-string safety rules, the brand pass) are folded into 5.0.0.
