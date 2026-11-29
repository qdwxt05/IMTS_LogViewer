# Independent category inspection implementation plan

1. DesktopChecks: fail on missing category tab; then assert raw inactive PDO rows, per-class defaults, absent configured ID diagnostic, and unchanged custom panels. Keep layout and jump regressions.
2. Core: build inspection directory from schema + detected and configured device IDs; add optional constant buffer sharing to DataView. Preserve existing active-only directory semantics and verified rows.
3. Desktop: add separate grouped tab, cancellable class load, virtualized variables with visibility, source-wide status and ruler. Reuse plot and active range/export controls. Revert target picker to manual mode; read prior saved configuration.
4. Verify with real full log, snapshot and legacy config; publish a fresh self-contained x64 package.
