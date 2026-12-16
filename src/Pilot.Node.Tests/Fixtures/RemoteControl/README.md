Probe of Claude Code 2.1.348 (2026-12-16), made by hand and never from a test; ids replaced by placeholders.

- `claude -p --input-format stream-json --output-format stream-json --verbose --remote-control <name>` is accepted and does nothing:
  no bridge id on the init line, none in the session's record under ~/.claude/sessions.
- A `remote_control` control request on stdin (the first line of remote-control-probe.jsonl) is answered with the session's `session_url`
  (the link the phone opens), its `bridge_session_id` and `bridge_epoch`. Other subtypes tried (`set_remote_control`, `remote_control_status`) are refused.
- The process ended by itself when its stdin closed.
