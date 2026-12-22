# MCP server

An [MCP](https://modelcontextprotocol.io) server that lets an assistant (Claude Code, Claude Desktop, any MCP client) read your configuration, compare environments, find variables, explain status problems and, if you allow it, change override values. It is a thin client over the REST API: it holds one API key and the API decides what that key may do. It adds restrictions (masking, plan then apply, confirmation), never permissions.

No release has been tagged yet, so nothing is published. On a `v*` tag the release workflow publishes the `config-server-mcp` image with the other images and packs the stdio server as a dotnet tool, attached to the GitHub Release as `ConfigServer.Mcp.<version>.nupkg` (it is not pushed to NuGet). Until then, build both from this repository (see Install).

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

Needs the .NET 10 SDK. Take `ConfigServer.Mcp.<version>.nupkg` from a GitHub Release (or `dotnet pack src/Application/ConfigServer.Application.Mcp -c Release -o out`) and install it from that folder. A local pack is versioned `0.0.0-dev`, a prerelease, so add `--prerelease` for it. The command is the same in PowerShell and bash:

```bash
dotnet tool install -g ConfigServer.Mcp --add-source ./out --prerelease
```

### Claude Code

Claude Code expands `${VAR}` in `.mcp.json` (project scope) when it starts the server, so the key can stay in your environment and out of the file. The `${CONFIG_SERVER_API_KEY}` placeholder must reach `claude` unexpanded: single quotes do that in both shells. Unquoted or in double quotes the shell substitutes it first: bash puts in your local value (so the key lands in the file), PowerShell reads a PowerShell variable of that name, usually unset, and passes an empty key.

PowerShell and bash (same line):

```powershell
claude mcp add --transport stdio --scope project --env CONFIG_SERVER_URL=https://config.example.com --env 'CONFIG_SERVER_API_KEY=${CONFIG_SERVER_API_KEY}' config-server -- config-server-mcp
```

Set the variable before starting Claude Code. PowerShell: `$env:CONFIG_SERVER_API_KEY = 'cfs_...'`; bash: `export CONFIG_SERVER_API_KEY='cfs_...'`.

To store the key itself instead (for example in your user configuration, `--scope user`), read it locally on purpose; the key is then written into the configuration file, so protect it:

```powershell
# PowerShell
claude mcp add --transport stdio --scope user --env CONFIG_SERVER_URL=https://config.example.com --env "CONFIG_SERVER_API_KEY=$env:CONFIG_SERVER_API_KEY" config-server -- config-server-mcp
```

```bash
# bash
claude mcp add --transport stdio --scope user --env CONFIG_SERVER_URL=https://config.example.com --env "CONFIG_SERVER_API_KEY=$CONFIG_SERVER_API_KEY" config-server -- config-server-mcp
```

### `.mcp.json` and Claude Desktop

`.mcp.json` (project, what the first command above writes):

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

`claude_desktop_config.json` (`%APPDATA%\Claude` on Windows, `~/Library/Application Support/Claude` on macOS): Claude Desktop does not expand `${VAR}`, so the key goes into the file as is; protect the file.

```json
{
  "mcpServers": {
    "config-server": {
      "command": "config-server-mcp",
      "env": { "CONFIG_SERVER_URL": "https://config.example.com", "CONFIG_SERVER_API_KEY": "cfs_..." }
    }
  }
}
```

Logs are on stderr (Claude Desktop: `%APPDATA%\Claude\logs\mcp-server-*.log`); stdout carries only the protocol.

## Streamable HTTP (shared or containerised)

The image `config-server-mcp` (and `deploy/docker-compose.mcp.yaml`) serves `/mcp` over streamable HTTP. It is single tenant by design:

- It calls the config server with its own **server-side API key**. It never forwards the caller's token (the MCP specification forbids token passthrough).
- Callers must send `Authorization: Bearer <CONFIG_SERVER_MCP_HTTP_TOKEN>`, a secret of this host (at least 24 characters, compared in constant time). The host refuses to start without it unless `CONFIG_SERVER_MCP_HTTP_ALLOW_ANONYMOUS=true`, which is accepted only when every address the server listens on is loopback (`ASPNETCORE_URLS`/`--urls`, `Kestrel:Endpoints`; `ASPNETCORE_HTTP_PORTS`/`HTTPS_PORTS` listen on every interface, so they are refused; with nothing set Kestrel uses `http://localhost:5000`). Otherwise startup fails with a message naming the address. The container image listens on `http://+:8080`, so anonymous mode never starts there. Everyone who holds the token acts with the one key, so scope the key accordingly and put a TLS reverse proxy in front.
- DNS rebinding protection: every request except `/health` must carry a `Host` that is loopback (`localhost`, `127.0.0.1`, `[::1]`, any port) or listed in `CONFIG_SERVER_MCP_HTTP_ALLOWED_HOSTS`, and, when a browser sends an `Origin`, an origin whose host is loopback or that is listed in `CONFIG_SERVER_MCP_HTTP_ALLOWED_ORIGINS`. Anything else gets `403 {"error": ...}` before the token is checked. Both lists are comma separated; a host entry is `name` (any port) or `name:port`, an origin entry is `scheme://host[:port]`; `*` is refused at startup. Behind Docker or a reverse proxy the `Host` the server sees is the service name or the public name, so list it: the compose overlay sets `mcp:8080` (other containers of the project); a proxy that forwards `Host: mcp.example.com` needs `mcp.example.com`. `/health` answers any `Host` and `Origin` (it returns only `{"status":"ok"}`), so container and Kubernetes probes keep working.
- Stateful sessions are the default, because asking the user to confirm a write (elicitation) needs a session. `CONFIG_SERVER_MCP_HTTP_STATELESS=true` removes sessions: elicitation then does not work and `apply_override_changes` refuses every call unless `CONFIG_SERVER_MCP_WRITE_NO_CONFIRM=true`.

### Run the image

`-e NAME` without a value hands the variable from your environment to the container, so the key and token do not appear on the command line. Set them first.

PowerShell:

```powershell
$env:CONFIG_SERVER_API_KEY = 'cfs_...'
$b = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
$env:CONFIG_SERVER_MCP_HTTP_TOKEN = -join ($b | ForEach-Object { $_.ToString('x2') })
docker run -d --name config-server-mcp -p 127.0.0.1:8090:8080 `
  -e CONFIG_SERVER_URL=https://config.example.com `
  -e CONFIG_SERVER_API_KEY `
  -e CONFIG_SERVER_MCP_HTTP_TOKEN `
  andradevio/config-server-mcp:<version>
```

bash:

```bash
export CONFIG_SERVER_API_KEY='cfs_...'
export CONFIG_SERVER_MCP_HTTP_TOKEN="$(openssl rand -hex 32)"
docker run -d --name config-server-mcp -p 127.0.0.1:8090:8080 \
  -e CONFIG_SERVER_URL=https://config.example.com \
  -e CONFIG_SERVER_API_KEY \
  -e CONFIG_SERVER_MCP_HTTP_TOKEN \
  andradevio/config-server-mcp:<version>
```

Clients on this machine reach `http://127.0.0.1:8090/mcp` (a loopback `Host`, allowed without configuration).

With the compose overlay next to `deploy/docker-compose.yaml`: it talks to the API over the compose network at `http://api:8080` and therefore sets `CONFIG_SERVER_MCP_ALLOW_INSECURE_URL=true`, and lists `mcp:8080` as an allowed host (override with `MCP_ALLOWED_HOSTS` / `MCP_ALLOWED_ORIGINS`). The compose file reads `MCP_API_KEY` and `MCP_HTTP_TOKEN`:

```powershell
# PowerShell
$env:MCP_API_KEY = 'cfs_...'
$b = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
$env:MCP_HTTP_TOKEN = -join ($b | ForEach-Object { $_.ToString('x2') })
docker compose -f deploy/docker-compose.yaml -f deploy/docker-compose.mcp.yaml up -d
```

```bash
# bash
export MCP_API_KEY='cfs_...'
export MCP_HTTP_TOKEN="$(openssl rand -hex 32)"
docker compose -f deploy/docker-compose.yaml -f deploy/docker-compose.mcp.yaml up -d
```

### Connect Claude Code over HTTP

Reading the token locally (it is then stored in Claude Code's configuration):

```powershell
# PowerShell
claude mcp add --transport http config-server https://mcp.example.com/mcp --header "Authorization: Bearer $env:MCP_HTTP_TOKEN"
```

```bash
# bash
claude mcp add --transport http config-server https://mcp.example.com/mcp --header "Authorization: Bearer $MCP_HTTP_TOKEN"
```

Keeping a placeholder that Claude Code expands from its environment at startup (`.mcp.json`, project scope; single quotes in both shells):

```powershell
claude mcp add --transport http --scope project config-server https://mcp.example.com/mcp --header 'Authorization: Bearer ${MCP_HTTP_TOKEN}'
```

## Settings

| Variable | Default | Meaning |
| --- | --- | --- |
| `CONFIG_SERVER_URL` | `http://localhost:5000` | API base URL. https required unless it points to this machine or the opt-in below is set |
| `CONFIG_SERVER_MCP_ALLOW_INSECURE_URL` | `false` | accept a plain http `CONFIG_SERVER_URL` on another host. The API key then travels unencrypted: only for a private network the traffic never leaves, such as a Docker compose network (the compose overlay sets it for `http://api:8080`) |
| `CONFIG_SERVER_API_KEY` | required | the scoped API key; always an API key, never a user password |
| `CONFIG_SERVER_MCP_READ_ONLY` | `false` | never register write tools |
| `CONFIG_SERVER_MCP_WRITE_NO_CONFIRM` | `false` | apply without asking the user when the client cannot (not recommended) |
| `CONFIG_SERVER_MCP_MAX_BYTES` | `65536` | cap of one result; longer config text is cut and flagged `truncated` |
| `CONFIG_SERVER_MCP_CALLS_PER_HOUR` | `200` | loop guard per process |
| `CONFIG_SERVER_MCP_HTTP_TOKEN` | required (HTTP) | bearer token callers of `/mcp` must send, at least 24 characters |
| `CONFIG_SERVER_MCP_HTTP_ALLOW_ANONYMOUS` | `false` | serve `/mcp` without a token; refused unless every listening address is loopback |
| `CONFIG_SERVER_MCP_HTTP_STATELESS` | `false` | no sessions (no write confirmation) |
| `CONFIG_SERVER_MCP_HTTP_ALLOWED_HOSTS` | loopback only | extra `Host` values accepted (`name` or `name:port`, comma separated, no `*`) |
| `CONFIG_SERVER_MCP_HTTP_ALLOWED_ORIGINS` | loopback only | extra browser origins accepted (`https://app.example.com`, comma separated, no `*`) |

A dev API started with its launch profile redirects http to https and the MCP server does not follow redirects (the key would go along): use `--no-launch-profile`, or the https URL.

## Secrets

The API masks them: `GET config/{app}/{env}?maskSecrets=true` (also on `files/{name}` and `overrides`) replaces the values of variables declared `secret` in `_variables.json` and of names that look like credentials (`password`, `secret`, `token`, `apiKey`, `connectionString`, `pwd`, `dsn`, `accessKey`, ...) with `***`, and lists the key paths in `X-Masked-Keys`. The MCP server always asks for it and has no way to reveal values. Without the flag the API behaves as before, so pipelines are unaffected.

Masking fails closed. The API confirms it with the `X-Masked-Keys-Count` header (on `config`, `files/{name}` and the `overrides` grid). An older API ignores `maskSecrets` and would answer in clear text without that header: every tool and resource that returns values (`get_config`, `get_file`, `compare_environments`, `get_overrides_grid`, `plan_override_changes`, `config://{app}/{environment}`) then discards the answer and fails with "API too old: it does not support maskSecrets. Upgrade the config server to a version with maskSecrets." Tools without values (`whoami`, lists, variables, status) keep working.

Limits: masking by name is advisory. Credentials under harmless names (a URL with `user:pass@`, a list of tokens in an array named `items`) are not caught; declare them `secret` in `_variables.json`. `get_file` returns the file parsed and re-rendered, so comments are not shown. `compare_environments` does not compare secret values (they are listed as `hiddenSecrets`). It reports values that differ only by type with the same text as equal (a `.env` value is always a string, so `"20"` from `prod.env` and `20` from `dev.yaml` match; `true`/`false` ignore case) and lists those keys in `typeOnlyDifferences`; `"20"` against `50` is still a change. The real boundary is the key: give an assistant a key for non-production environments or for apps without secrets.

## Writes

1. `plan_override_changes` reads the current etag and grid, refuses keys that are declared secret or look like credentials (secret values do not travel through the model), asks the API for a dry run with that etag and returns a `planId`, a before and after summary, the files that would be written and warnings (comments in rewritten files are lost). Plans live 10 minutes, in memory, for one session, and can be applied once.
2. `apply_override_changes` asks the user to confirm through MCP elicitation, showing the summary. If the client cannot ask, nothing is written (unless the operator set `CONFIG_SERVER_MCP_WRITE_NO_CONFIRM=true`). It sends the plan's etag, so a change made by someone else in between gives a conflict and a new plan.

Config values are text written by other people. Do not give an assistant write tools in the same session as content you do not trust; the confirmation is the safety net.

## Audit and limits

One line per call on stderr: tool, target, outcome, HTTP status, duration and the key prefix (`cfs_xxxxxxxx`); never values and never the key. Requests send `User-Agent: config-server-mcp/<version>`, and both hosts announce the same version in the MCP server info: the build's informational version without the `+commit` suffix (`0.0.0-dev` for a local build, the tag's version for a release). The API keeps its own audit log, so changes made through the MCP are recorded on the server too: who (the API key id and name), when, from where, which app/environment/file and the `scope:key` list of an overrides change, with dry-run plans (`PUT api/apps/{app}/overrides?dryRun=true`) marked as such. It never records values, request or response bodies, query strings (so `maskSecrets=true` and any `search` text never reach it), tokens or keys. It is written to `data/audit.jsonl` (rotated by size) and read by a global admin, never by an API key, with `GET api/audit` (filters `from`, `to`, `actor`, `app`, `environment`, `action`, `outcome`, `limit`). Settings: `Audit:Enabled` (default true), `Audit:Path`, `Audit:MaxBytes`, `Audit:MaxFiles`, `Audit:IncludeReads` (default false: plain reads are not recorded; denied ones always are). It records the API side; the stderr line above is the MCP side. Writes of several files are not atomic on disk (a known API gap).

## Troubleshooting

- `CONFIG_SERVER_API_KEY is required`: set the variable in the client's `env`.
- `403 ... not allowed`: the key lacks that app, environment or permission. `whoami` shows its grants.
- `redirect`: see the launch-profile note above, or point `CONFIG_SERVER_URL` at the final https address.
- `must use https unless it points to this machine`: use the https URL, or on a private network only set `CONFIG_SERVER_MCP_ALLOW_INSECURE_URL=true`.
- `API too old: it does not support maskSecrets`: the config server predates masking; upgrade it.
- `403 Host not allowed` / `Origin not allowed` (HTTP host): add the name clients use to `CONFIG_SERVER_MCP_HTTP_ALLOWED_HOSTS` (or the page's origin to `_ALLOWED_ORIGINS`).
- `ALLOW_ANONYMOUS=true is accepted only when the server listens on loopback addresses only`: bind to `http://127.0.0.1:<port>` or set a token.
- Write tools missing: the key has no write grant, or `CONFIG_SERVER_MCP_READ_ONLY` is set. The startup log says which.
- `This client cannot ask the user to confirm`: the client does not support elicitation.
