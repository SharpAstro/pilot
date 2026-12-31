Probe of Claude Code 2.1.348 (2026-12-16), made by hand and never from a test; ids replaced by placeholders.

- `claude -p --input-format stream-json --output-format stream-json --verbose --remote-control <name>` is accepted and does nothing:
  no bridge id on the init line, none in the session's record under ~/.claude/sessions.
- A `remote_control` control request on stdin (the first line of remote-control-probe.jsonl) is answered with the session's `session_url`
  (the link the phone opens), its `bridge_session_id` and `bridge_epoch`. Other subtypes tried (`set_remote_control`, `remote_control_status`) are refused.
- The process ended by itself when its stdin closed.

question-in-app.jsonl, of Claude Code 2.1.358 (2026-12-31), made by hand too: a person answered the watchtower's kind of question (`AskUserQuestion`) in the Claude app on a phone. The session was in print mode with its
prompts on stdio, so the question went to stdout as well.

- Once it was answered in the app, the request on stdout was called off (`control_cancel_request`), and the result line of the call then has what was chosen (`tool_use_result.answers`, by the question's text).
- A permission prompt of a tool reached the app the same way, with "Allow once" and "Deny". A question can offer more than that.
- Once its session is over, the app shows a question as plain text with no buttons.
