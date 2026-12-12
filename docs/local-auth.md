# Built-in authentication (no identity provider)

For a homelab or a small team you do not need Keycloak or any OpenID Connect provider. With `Auth:Mode=Local` the server
keeps its own users and passwords, signs its own tokens and shows a sign-in form. Everything else (roles, per-app and
per-environment access, API keys) works exactly as with an identity provider.

It is less capable than a real identity provider: no single sign-on, no multi-factor, no password policy beyond a minimum
length, one server process. Use a provider when you need those; see [keycloak-setup.md](keycloak-setup.md).

## Quickest way: Docker Compose

```
ADMIN_PASSWORD='at least 10 characters' docker compose -f deploy/docker-compose.yaml up -d
```

Open http://localhost:8080. This runs [deploy/docker-compose.yaml](../deploy/docker-compose.yaml): the API, the web UI,
and two volumes (your configurations, and the users and keys). Images are published from version 0.2.0; before that, add
`--build`. In PowerShell set `$env:ADMIN_PASSWORD` first.

## Turn it on

Set these environment variables (or the same names in `.env`, with `__` for sections):

```
Auth__Mode=Local
Auth__Local__AdminUsername=admin
Auth__Local__AdminPassword=<at least 10 characters>
```

On the first start, when there are no users, the server creates that administrator. Without `AdminPassword` it generates a
random password and writes it to the log once (look for "Created the first administrator"). The two settings are read
only while there are no users; changing them later does nothing.

Run it over HTTPS (a reverse proxy is fine): passwords and tokens travel in clear text otherwise.

## Where the data lives

| Setting | Default | What |
| --- | --- | --- |
| `Auth:Local:UsersPath` | `data/users.json` | Users with PBKDF2-SHA256 password hashes (600,000 iterations). |
| `Auth:Local:SigningKeyPath` | `data/auth-signing.key` | Random key that signs the tokens. Created on first start. |
| `Auth:Local:SigningKey` | empty | Base64 key (32+ bytes) instead of the file, e.g. from a secret store. |
| `Auth:Local:TokenLifetimeMinutes` | `480` | Sign-in lasts this long; the open tab renews it. |
| `Auth:Local:MaxFailedAttempts` / `LockoutMinutes` | `5` / `5` | Failed sign-ins per username and address before a lockout. |

Both files must be outside the config files folder (the server refuses to start otherwise). Mount a volume for
`/app/data` in Docker and back it up with the API keys. Deleting the signing key signs everyone out.

## Users and roles

Sign in, open **Users** (visible to global administrators) to add people, change their roles, disable them, set a new
password or delete them. Roles are the usual strings: `config:read`, `config:write:billing-service`,
`config:read:billing-service:prd`, `config:admin` (global only). Role changes, disabling and deleting take effect on the
user's next request: the token only proves who they are, the roles are read from the store every time.

Everyone can change their own password from the account menu. The server always keeps one enabled global administrator.

Lost the only administrator's password? Stop the server, delete `users.json` (the other settings stay), set
`Auth__Local__AdminPassword` and start it again: a new administrator is created. All other users are lost with the file,
so back it up first or recreate them.

## API

`POST api/auth/login {username,password}` returns `{token,expiresAt,username,name}`; send the token as
`Authorization: Bearer <token>`. `POST api/auth/refresh` and `POST api/auth/password {currentPassword,newPassword}` return a fresh
token. Administrators manage users with `GET|POST api/users`, `PUT|DELETE api/users/{username}` and
`POST api/users/{username}/password`. Applications and pipelines should keep using API keys.
