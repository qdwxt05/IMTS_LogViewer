# Timestamped Logs directories

- At valid Start, reserve a new directory under executable sibling `Logs`, using system local time `YYYY-MM-DD_HH-mm-ss`; use `_02`, `_03` on collision via exclusive mkdir. Reuse no existing batch directories, including symlinks. Preserve remote subdirectories under the reserved directory.
- Save location is read-only. Remove manual location/browse. Initially show the `Logs` base, then display the exact batch directory and open it via the folder button. SSH address and remote directory remain editable.
- RED: exercise local timestamp naming, collision isolation, browse replacement, and full loopback GUI saving/opening the active batch. GREEN: implement and rerun tests. Build, smoke-test, refresh usage/source, and verify published output.
