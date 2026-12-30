# With coding assistants

For WinForms edits, the `unison-preview-winforms` skill and `render_form` MCP tool provide [local previews and visual comparisons](render-form.md). No server login is needed. Only preview trusted inputs because project evaluation, build targets and component code run with local permissions.

`plugin/unison-ui-automation` teaches coding assistants to use this library: getting started, adding the endpoint to an
app, writing tests, running and debugging them, setting up a shared server and its lab computers and virtual
machines, and finding out why a setup does not work. It is an [Agent Plugins](https://agent-plugins.org/) plugin of skills
and an MCP server, and this repository is its marketplace for Claude Code and Codex.

**The MCP server** is `unison mcp`, which the assistant starts itself (the Studio's installer puts
`unison` on the user's PATH). Over standard input and output it gives the assistant:

- **Runs:** `server_info`, `list_computers`, `list_suites`, `list_tests` (with each test's skip reason, explicit mark, retries, timeout and case), `list_setups`; `run_tests` (a test project,
  built and sent, or a kept suite, on a setup or on computers, with filters and parameters; it returns at once. Filters:
  `tests` (ids, names or patterns with `*` and `?`), `tags`, `exclude_tags`, `scenarios`; run options `retries`,
  `test_timeout_seconds`, `fail_fast`; `rerun_failed` takes an earlier run and runs its failed and not run tests again);
  `run_status` (each test's outcome, attempts, skip reason and failure, waiting if asked); `list_runs`, `list_run_files`, `read_run_file` (a
  picture as an image, a step's control tree as compact text); `cancel_run`.
- **Computers:** `get_computer` and `release_computer` (a virtual machine by hand), `screenshot` (a desktop).
- **Apps**, on any computer whose host is up, through the server: `launch_app` (testers) starts an app there and
  leaves it running: a name of the host's catalogue (a machine got by hand has the server's own apps), an executable of
  that computer, or a folder of the assistant's computer, such as a build's output, sent and copied there once for each
  content. `list_apps`, `app_tree` (one control per line, with
  `find` to keep only the matching ones), `describe_control`, `app_picture`, `start_recording` and `stop_recording`
  (what a person does, as test code), and `act` (testers), which calls the app as `unison app` does on its own
  computer, through the server and that computer's host, and ends with the control's state. The server's
  `AppCallAsync` does it, and its log says who called what in which app.

It uses the server the command line would: this computer's own, or `UNISON_SERVER`, `UNISON_USER`,
`UNISON_FINGERPRINT` and `UNISON_PASSWORD` from the environment (or `--server`, `--user`,
`--fingerprint` after `mcp`). The server checks the person's role on every call. People, configuration, lab computers,
deleting suites and taking control of a desktop are not offered: those stay in the Studio. Runs started through it are
marked as started through an assistant, in History and in the server's log.

```
/plugin marketplace add <local-checkout-path>
/plugin install unison-ui-automation@unison
```

In Codex, run `codex plugin marketplace add <local-checkout-path>`, then `codex plugin add unison-ui-automation@unison`
(or `/plugins` inside Codex). A project made with `dotnet new unison-uitest` carries the skills for writing and running tests and an
`AGENTS.md`, so an assistant opened in it needs nothing installed.
