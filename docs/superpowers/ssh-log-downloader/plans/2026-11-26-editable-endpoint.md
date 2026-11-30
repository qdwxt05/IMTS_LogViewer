# Editable SSH address correction

Scope: Keep Windows EXE, remote/local paths, password prompt, concurrent transfers and UI feedback. Default `sinsegye@192.168.250.150:2224`. Replace fixed server display with editable `用户名@主机:端口` field; no persistence of entered address or password across restart. Validate before networking; pin each host/port independently (preserve existing default pin).

- [ ] RED: assert corrected default and editable field, endpoint parsing and pin isolation; exercise live GUI using a genuinely typed loopback endpoint and reject malformed input before starting.
- [ ] GREEN: implement editable/validated address and use selected connection for SSH, auth error, and trust prompt. Run full tests.
- [ ] Build updated EXE, smoke-launch from unrelated CWD, refresh instructions + ZIP, verify final hashes and file integrity.

Scope addendum: Remote directory editable (default existing absolute path); local output editable or selectable (default EXE sibling log). Typed relative paths resolve against EXE directory. Selected folder is used directly. Verify changed remote and local paths in same loopback run, including creation of a new nested destination.
