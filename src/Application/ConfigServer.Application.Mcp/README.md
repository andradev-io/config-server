# ConfigServer.Mcp

MCP server (stdio) for [config-server](https://github.com/andradev-io/config-server). Needs a scoped API key. The package is attached to the GitHub Release (not pushed to NuGet); install it from the folder holding the `.nupkg`:

```
dotnet tool install -g ConfigServer.Mcp --add-source ./out --prerelease
```

Run it (an MCP client normally starts it for you with these variables in its `env`):

```bash
# bash
CONFIG_SERVER_URL=https://config.example.com CONFIG_SERVER_API_KEY='cfs_...' config-server-mcp
```

```powershell
# PowerShell
$env:CONFIG_SERVER_URL = 'https://config.example.com'; $env:CONFIG_SERVER_API_KEY = 'cfs_...'; config-server-mcp
```

See `docs/mcp.md` in the repository.
