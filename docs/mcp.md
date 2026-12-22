# MCP server

An [MCP](https://modelcontextprotocol.io) server that lets an assistant (Claude Code, Claude Desktop, any MCP client) read your configuration, compare environments, find variables, explain status problems and, if you allow it, change override values. It is a thin client over the REST API: it holds one API key and the API decides what that key may do. It adds restrictions (masking, plan then apply, confirmation), never permissions.

Not published anywhere yet: build it from this repository or take the release assets (see Install).

## What it can and cannot do

| Tool | What it does | Key needed |
| --- | --- | --- |
| `whoami` | the key's grants, and whether write tools are on | any |
| `list_apps`, `list_environments`, `list_files` | what the key can see | read |
| `get_config` | merged config of an app and environment (json, yaml, env) | read on that environment |
| `get_file` | one raw file (`dev.yaml`, `default.json`), parsed and re-rendered | read |
| `compare_environments` | key-level diff of two environments | read on both |
| `find_variable`, `get_variable` | where a key is defined or inherited, type, secret flag. No values | read (filtered to the key's scope) |
| `app_status` | missing required variables, type mismatches, secrets in plain text per environment | read (filtered) |
| `get_overrides_grid` | the variables grid with effective values, plus the etag | read (filtered) |
| `plan_override_changes` | dry run of up to 20 changes (a scope is `default` or an environment); writes nothing | write |
| `apply_override_changes` | writes a plan, after the user confirms | write |

Also resources (`config://apps`, `config://{app}/{environment}`, `config-status://{app}`) and three prompts (`compare-environments`, `explain-app-status`, `propose-override-change`).

Never available through MCP: secret values (always `***`), API keys, users, access grants, raw file writes or deletes, environment management, declared-variable edits.

## Create a key

Use the API Keys screen (needs `config:admin`) and give the MCP key the least it needs: only the apps and environments it should read, `read` permission, an expiry. A key limited to some environments works: the overrides, status and variable endpoints return a view filtered to those environments, like they do for people.

Write tools are registered only when the key has `write` on at least one scope. Use one read key for daily work and a separate write key only when you want edits. The API still enforces the scopes: a key that can write `dev` only cannot plan changes for `prod`, and the `default` scope needs write on all environments of the app. Set `CONFIG_SERVER_MCP_READ_ONLY=true` to keep the tools off even with a write key.

## Install (stdio)

Needs the .NET 10 SDK. Take `ConfigServer.Mcp.<version>.nupkg` from a GitHub Release (or `dotnet pack src/Application/ConfigServer.Application.Mcp -c Release -o out`) and install it from that folder:

```powershell
dotnet tool install -g ConfigServer.Mcp --add-source ./out
```

Claude Code (the key stays in your shell environment):

```powershell
claude mcp add --transport stdio --scope user --env CONFIG_SERVER_URL=https://config.example.com --env CONFIG_SERVER_API_KEY=${CONFIG_SERVER_API_KEY} config-server -- config-server-mcp
```

`.mcp.json` (project) or `claude_desktop_config.json` (`%APPDATA%\Claude`):

```json
{
  "mcpServers": {
    "config-server": {
      "command": "config-server-mcp",
      "env": { "CONFIG_SERVER_URL": "https://config.example.com", "CONFIG_SERVER_API_KEY": "${CONFIG_SERVER_API_KEY}" }
    }
  }
}
```

`${VAR}` is expanded by Claude Code. Claude Desktop does not expand it: the key goes into the file, so protect the file. Logs are on stderr (Claude Desktop: `%APPDATA%\Claude\logs\mcp-server-*.log`); stdout carries only the protocol.

## Streamable HTTP (shared or containerised)

The image `config-server-mcp` (and `deploy/docker-compose.mcp.yaml`) serves `/mcp` over streamable HTTP. It is single tenant by design:

- It calls the config server with its own **server-side API key**. It never forwards the caller's token (the MCP specification forbids token passthrough).
- Callers must send `Authorization: Bearer <CONFIG_SERVER_MCP_HTTP_TOKEN>`, a secret of this host (at least 24 characters, compared in constant time). The host refuses to start without it unless `CONFIG_SERVER_MCP_HTTP_ALLOW_ANONYMOUS=true` (local tests only). Everyone who holds that token acts with the one key, so scope the key accordingly and put a TLS reverse proxy in front.
- Stateful sessions are the default, because asking the user to confirm a write (elicitation) needs a session. `CONFIG_SERVER_MCP_HTTP_STATELESS=true` removes sessions: elicitation then does not work and `apply_override_changes` refuses every call unless `CONFIG_SERVER_MCP_WRITE_NO_CONFIRM=true`.

```powershell
claude mcp add --transport http config-server https://mcp.example.com/mcp --header "Authorization: Bearer $env:MCP_HTTP_TOKEN"
```

## Settings

| Variable | Default | Meaning |
| --- | --- | --- |
| `CONFIG_SERVER_URL` | `http://localhost:5000` | API base URL. https required unless it points to this machine |
| `CONFIG_SERVER_API_KEY` | required | the scoped API key; always an API key, never a user password |
| `CONFIG_SERVER_MCP_READ_ONLY` | `false` | never register write tools |
| `CONFIG_SERVER_MCP_WRITE_NO_CONFIRM` | `false` | apply without asking the user when the client cannot (not recommended) |
| `CONFIG_SERVER_MCP_MAX_BYTES` | `65536` | cap of one result; longer config text is cut and flagged `truncated` |
| `CONFIG_SERVER_MCP_CALLS_PER_HOUR` | `200` | loop guard per process |
| `CONFIG_SERVER_MCP_HTTP_TOKEN`, `_ALLOW_ANONYMOUS`, `_STATELESS` | | HTTP host only, see above |

A dev API started with its launch profile redirects http to https and the MCP server does not follow redirects (the key would go along): use `--no-launch-profile`, or the https URL.

## Secrets

The API masks them: `GET config/{app}/{env}?maskSecrets=true` (also on `files/{name}` and `overrides`) replaces the values of variables declared `secret` in `_variables.json` and of names that look like credentials (`password`, `secret`, `token`, `apiKey`, `connectionString`, `pwd`, `dsn`, `accessKey`, ...) with `***`, and lists the key paths in `X-Masked-Keys`. The MCP server always asks for it and has no way to reveal values. Without the flag the API behaves as before, so pipelines are unaffected.

Limits: masking by name is advisory. Credentials under harmless names (a URL with `user:pass@`, a list of tokens in an array named `items`) are not caught; declare them `secret` in `_variables.json`. `get_file` returns the file parsed and re-rendered, so comments are not shown. `compare_environments` does not compare secret values (they are listed as `hiddenSecrets`). The real boundary is the key: give an assistant a key for non-production environments or for apps without secrets.

## Writes

1. `plan_override_changes` reads the current etag and grid, refuses keys that are declared secret or look like credentials (secret values do not travel through the model), asks the API for a dry run with that etag and returns a `planId`, a before and after summary, the files that would be written and warnings (comments in rewritten files are lost). Plans live 10 minutes, in memory, for one session, and can be applied once.
2. `apply_override_changes` asks the user to confirm through MCP elicitation, showing the summary. If the client cannot ask, nothing is written (unless the operator set `CONFIG_SERVER_MCP_WRITE_NO_CONFIRM=true`). It sends the plan's etag, so a change made by someone else in between gives a conflict and a new plan.

Config values are text written by other people. Do not give an assistant write tools in the same session as content you do not trust; the confirmation is the safety net.

## Audit and limits

One line per call on stderr: tool, target, outcome, HTTP status, duration and the key prefix (`cfs_xxxxxxxx`); never values and never the key. Requests send `User-Agent: config-server-mcp/<version>`. The API itself has no audit log yet; adding one (who changed what, when, from where) is the recommended next step before using write tools on production, and is a separate piece of work. Writes of several files are not atomic on disk (a known API gap).

## Troubleshooting

- `CONFIG_SERVER_API_KEY is required`: set the variable in the client's `env`.
- `403 ... not allowed`: the key lacks that app, environment or permission. `whoami` shows its grants.
- `redirect`: see the launch-profile note above, or point `CONFIG_SERVER_URL` at the final https address.
- Write tools missing: the key has no write grant, or `CONFIG_SERVER_MCP_READ_ONLY` is set. The startup log says which.
- `This client cannot ask the user to confirm`: the client does not support elicitation.
