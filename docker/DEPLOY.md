# OpenSO Deployment Runbook

How to stand up a public OpenSO server (game server + database + HTTPS API), the website, and
email-verification registration. This is the from-zero recipe.

> Hosting model: a single Linux box runs everything via Docker. The website is static (GitHub Pages).
> Cloudflare provides DNS. Domains used below: **`openso.org`** (website), **`api.openso.org`** (HTTPS
> API), **`game.openso.org`** (raw game traffic). Change these if your domain differs.

---

## 0. Architecture at a glance

```
                 player browser                         game client (OpenSO.exe)
                       |                                         |
        https://openso.org (GitHub Pages)            auth + city list over HTTPS
                       |                                         |
            POST userapi/registration  ──────────►  https://api.openso.org  (Cloudflare DNS-only)
                                                          |  :443  Caddy (auto-TLS)
                                                          ▼  :9000  UserApi
   ┌──────────────────────────── the box (Docker) ───────────────────────────┐
   │  caddy  ──►  openso-server (UserApi 9000 + city 33100 + lots 34100 +     │
   │                              tasks 35100)  ◄──►  mariadb                 │
   └──────────────────────────────────────────────────────────────────────────┘
                       ▲
        game.openso.org:33101/34101  (raw TCP, Cloudflare DNS-only)  ◄── game client gameplay
```

The API is HTTP-only inside the box (port 9000); **Caddy** terminates HTTPS in front of it because the
website and the email links must be `https://`. The **game ports are raw TCP** and cannot go through
Cloudflare's HTTP proxy, so `game.openso.org` must be a **DNS-only** record straight to the box.

---

## 1. What to procure (the only things only you can do)

| Item | Recommendation |
|---|---|
| **Linux box** | A ~2 vCPU / 4 GB US-East VPS with **bundled transfer**, **Ubuntu 24.04 LTS x64** (server target is `linux-x64`). Best value (2026): **Vultr High Frequency, $24/mo** (2 vCPU / 4 GB / 128 GB NVMe / 3 TB) — fast cores help lot-sim responsiveness; or **Vultr Regular, $20** (80 GB SSD); or **DigitalOcean Basic, $24** (4 TB transfer, top reliability). Budget: **Contabo VPS 10 ~$6/mo** (NYC, oversold/slow) or **Hetzner EU CX23 ~$6.50** (20 TB, but +100 ms US latency). 4 GB is plenty; resize later if lots get busy. **Avoid** per-GB-egress clouds (GCP/raw EC2), **Hetzner US** (tripled mid-2026 + transfer slashed), and **Oracle Always Free** (idle reclamation takes down a low-population server). |
| **Domain** | `openso.org` (or yours), added to **Cloudflare** (free plan is fine). |
| **SMTP provider** | For the verification emails. Mailgun / SendGrid / Amazon SES / Postmark, or for tiny scale a Gmail app-password. You need host, port, user, password, and a sender like `noreply@openso.org`. Set up **SPF + DKIM** on the domain or the mail lands in spam. |
| **TSO game files** | Your own copy of *The Sims Online* `TSOClient/` (the one with `tuning.dat`) — from archive.org. **Never redistribute these**; the host supplies their own. |

---

## 2. DNS (Cloudflare)

Add these records (Cloudflare → DNS):

| Type | Name | Value | Proxy |
|---|---|---|---|
| A | `api` | `<BOX_IP>` | **DNS only (grey cloud)** — Caddy needs the ACME challenge to reach the box |
| A | `game` | `<BOX_IP>` | **DNS only (grey cloud)** — raw game TCP can't be proxied |
| A | `@` (openso.org) | `185.199.108.153` (+ `.109`, `.110`, `.111` `.153`) | proxied or DNS-only — GitHub Pages apex IPs |
| CNAME | `www` | `voicemxil.github.io` | proxied or DNS-only |

(If you put `openso.org` behind Cloudflare's proxy, set SSL/TLS mode to **Full**.)

---

## 3. Prepare the box

```bash
# Install Docker + compose plugin (Ubuntu)
curl -fsSL https://get.docker.com | sh
sudo usermod -aG docker $USER   # re-login after this

# Open the firewall (ufw example)
sudo ufw allow 80,443/tcp                 # Caddy / HTTPS API
sudo ufw allow 33100:33101,34100:34101,35100:35101/tcp   # game traffic
sudo ufw enable
# Note: do NOT expose 3306 (MariaDB) or 9000 (raw API) publicly — Caddy fronts 9000.

# Get the deploy files onto the box (clone the repo, or copy just the docker/ folder + TSO files)
git clone https://github.com/voicemxil/OpenSO.git
cd OpenSO
```

Put your TSO files at `docker/tso/TSOClient/` (so `docker/tso/TSOClient/tuning.dat` exists), or set
`TSO_GAME_PATH` to wherever they live.

---

## 4. Configure (`docker/config.json` + a `.env`)

Box-local config is deliberately **kept out of git** — `docker/config.json`, `docker/.env`, and
`docker/docker-compose.override.yml` are all in `.gitignore` — so a `git pull` on the box never fights your
local secrets or tweaks. The repo ships *examples/defaults*; you create your real files once and edit only
those, never the tracked files.

**`docker/config.json`** — copy it from the tracked example, then fill in the real values:

```bash
cp docker/config.example.json docker/config.json    # your real config; gitignored, so pulls won't touch it
```

- `userApi.smtpHost / smtpPort / smtpUser / smtpPassword` → your SMTP provider's credentials
  (`smtpPassword` ships as `REPLACE_WITH_SMTP_APP_PASSWORD`). Having all four present is what turns email
  verification **on** (`SmtpEnabled`). Remove them to fall back to open (no-email) registration.
- `database.connectionString` → set `pwd=` (ships as `CHANGE_ME`) to your real DB password (see `.env` below).
- `secret` → leave as `"GENERATE"` (the container generates a random one on first boot) or set your own
  64-hex string.
- `services.*.public_host` → already `game.openso.org:<port>`; change if your game host differs.
- `userApi.cdnUrl` → `https://api.openso.org` (already set; where the client fetches lot thumbnails).

**`docker/.env`** (create it) — overrides the compose defaults so secrets aren't the well-known ones, and
points Caddy/mounts at your box without editing tracked files:

```env
DB_ROOT_PASSWORD=<a-strong-root-password>
DB_PASSWORD=<a-strong-fso-password>       # must equal the pwd= in config.json connectionString
OPENSO_API_DOMAIN=api.openso.org          # public API hostname; Caddy reads it as {$OPENSO_API_DOMAIN:…}
OPENSO_ACME_EMAIL=admin@openso.org        # Let's Encrypt account/expiry email
TSO_GAME_PATH=./tso/TSOClient
```

**`docker/docker-compose.override.yml`** (optional, create only if needed) — box-specific *structural*
compose tweaks (port remaps, resource limits, extra volumes) go here, **never** in the tracked
`docker-compose.yml`. Compose auto-merges an override file that sits next to the compose file **when you run
from the `docker/` directory** — which the update/deploy scripts do (`cd docker` first), so overrides apply
to the nightly auto-update too. If you instead run `docker compose -f docker/docker-compose.yml …` from the
repo root, an explicit `-f` disables auto-merge, so add `-f docker/docker-compose.override.yml` as well.
Example (`docker/docker-compose.override.yml`):

```yaml
services:
  openso-server:
    deploy:
      resources:
        limits:
          memory: 3g
```

---

## 5. Bring it up

The server image is **built by CI and published to GHCR**, so the box never compiles anything — it just
pulls. The box tracks **`:release`** (set in docker-compose.yml): a stamped image cut when a release tag
is pushed (release.yml). **Releases are plain semantic version tags (`v0.1.0`, `v0.2.0`, …) and nothing
else**: the workflow rejects suffixed or legacy-style tags (`v0.5.0-beta`, `dev-3`), because a suffixed
version is reported wrongly to clients and is ignored by the delta chain. Main-branch builds are `:edge`
(docker.yml) — dirty, for testing, never deployed. `:release` is the channel you deploy. From the repo root:

```bash
docker compose -f docker/docker-compose.yml pull        # download prebuilt server + mariadb + caddy
docker compose -f docker/docker-compose.yml up -d
docker compose -f docker/docker-compose.yml logs -f openso-server   # watch startup
```

To ship new server code: cut a release (`git tag v0.2.2 && git push origin v0.2.2`) → release.yml builds the
stamped image as `:v0.2.2`, publishes the client downloads, and only then, as its last job, moves
`:release` → the box's nightly timer (below) pulls it. Because `:release` moves last, the server can never
advertise a version whose clients are not downloadable yet; and it never moves backwards, so re-running an
old release leaves production alone. To deploy immediately instead of waiting for the timer, run
`docker/openso-update.sh` on the box (it backs up first; see "Backups").

> **One-time:** make the GHCR package public so the box can pull without logging in — GitHub →
> your packages → `openso-server` → Package settings → Change visibility → Public. Otherwise run
> `docker login ghcr.io` on the box with a PAT that has `read:packages`.

`entrypoint.sh` (baked into the image) auto-generates the `secret` (if `GENERATE`), runs `db-init`
(creates all `fso_*` tables and applies pending migrations), then `run`. **If a migration fails the
container exits instead of starting the server** on a half-migrated database; `docker compose logs
openso-server` shows which script failed. Caddy fetches a Let's Encrypt cert for `api.openso.org` on first
request.

Quick checks:
```bash
curl -s https://api.openso.org/cityselector/app/InitialConnectServlet | head   # API reachable over HTTPS
```

To re-run migrations after a server update that changes the schema:
```bash
docker compose -f docker/docker-compose.yml exec openso-server dotnet FSO.Server.Core.dll db-init
```

---

## 6. Create an admin user

Register one account (via the website once it's up, or by POSTing to the API), then promote it in the DB:

```bash
docker compose -f docker/docker-compose.yml exec mariadb \
  mariadb -ufsoserver -p fso -e \
  "UPDATE fso_users SET is_admin=1, is_moderator=1 WHERE username='YOURNAME';"
```

That account can then use the admin webapp (`TSOClient/FSO.Server/Admin`, separate build) to manage
shards, users, events, and — later — updates.

---

## 8. How registration works (email verification)

1. `register.html` → `POST https://api.openso.org/userapi/registration/request` with `email` +
   `confirmation_url` (`…/confirm.html?token=%token%`).
2. Server emails a link with `%token%` substituted (via your SMTP).
3. Player clicks it → `confirm.html` → `POST userapi/registration/confirm` with `username,password,token`
   → account created.
4. Password reset is the same shape via `userapi/password/request` + `reset.html`.

Test the loop end to end with a real inbox before launch. If emails don't arrive, it's almost always SMTP
creds or missing SPF/DKIM, not the server.

---

## 9. Point the game client at the server

- **Quick:** on the client login screen press **F1** → set the API URL to your own server.
- **For distribution:** `GameEntryUrl`/`CitySelectorUrl` in `TSOClient/FSO.UI/GlobalSettings.cs` already
  default to `https://api.openso.org` — released client builds point at this server out of the box, no
  patch needed. **Migration note:** an existing install with a saved config pointing at the old
  `http://api.freeso.org` is auto-migrated to `https://api.openso.org` on load (see the `GameEntryUrl`
  check in `GlobalSettings.cs`); if you're running your *own* server under a different domain, still set it
  via F1 or your own client config.

---

## 9b. Updates — server auto-update + client patching

Two independent mechanisms. Both key off the **same release tag**, a plain semver tag (`v0.2.1`).

### Nightly warned restart (fully automatic, like FreeSO)

The server restarts itself every night with a player warning — this is FreeSO's native **`shutdown` task**
in the `tasks` schedule (`config.json`, `"cron": "0 9 * * *"` = 09:00 UTC ≈ 4–5 AM US East). It broadcasts
a **15-minute countdown** to everyone online (*"The game server will go down for maintenance in N
minutes"* at 15/10/5/4/3/2/1 min + 30 s), **saves all lots**, then exits cleanly; `restart: unless-stopped`
brings it back. No external trigger, no auth — it's in the config. (Adjust the cron time to taste; the
container runs UTC.)

### Server image auto-update (the box upgrades itself)

A separate nightly systemd timer (**09:30 UTC**, just after the restart) pulls `:release` and recreates the
server **only if the image changed** — a normal night is a no-op, a release night is a brief swap onto the
already-emptied server. On a release night the swap runs in a safe order: stop the old server (it saves
every open lot; `stop_grace_period` gives it two minutes), run `openso-backup.sh`, then start the new
image. If the backup fails, the old server is started again and nothing is swapped. Install it once on
the box:

```bash
# from the repo root on the box (adjust paths in the unit files if you cloned elsewhere than /root/OpenSO)
chmod +x docker/openso-update.sh
sudo cp docker/systemd/openso-update.service docker/systemd/openso-update.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now openso-update.timer
systemctl list-timers openso-update.timer        # confirm next run (~09:30 UTC)
sudo systemctl start openso-update.service        # optional: run an update check right now
```

Because the box tracks `:release` (not `:edge`/main), it only ever moves to a **cut release**. Pin a
specific version in docker-compose.yml (e.g. `:v0.2.1`) to freeze the box and skip auto-updates.

### Backups

`openso-backup.sh` writes three files per run to `/root/backups/openso/` (override with
`OPENSO_BACKUP_DIR`), sharing one UTC stamp, and keeps 14 days of them (`OPENSO_BACKUP_KEEP_DAYS`):

| File | Contents |
|---|---|
| `openso-<stamp>-db.sql.gz` | full dump of the `fso` database (consistent snapshot, no locking) |
| `openso-<stamp>-nfs.tar.gz` | `docker/nfs/` — every lot and object save file |
| `openso-<stamp>-config.tar.gz` | `config.json`, `.env`, and any compose override — **contains secrets** |

It runs nightly at **09:22 UTC** (after the warned restart has saved every lot, before the 09:30 update
check) and again automatically right before any image swap. Install the timer once:

```bash
chmod +x docker/openso-backup.sh
sudo cp docker/systemd/openso-backup.service docker/systemd/openso-backup.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now openso-backup.timer
sudo systemctl start openso-backup.service        # take one now
journalctl -u openso-backup.service -n 20         # see the result
```

These backups live **on the box**. If losing the box must not lose the game, also copy
`/root/backups/openso/` somewhere else on a schedule.

Restore (always use a db dump and an nfs archive from the **same** stamp; stop the game server first so
nothing writes during the restore):

```bash
cd /root/OpenSO/docker
docker compose stop openso-server
zcat /root/backups/openso/openso-<stamp>-db.sql.gz | \
  docker compose exec -T mariadb sh -c 'exec mariadb -u"$MARIADB_USER" -p"$MARIADB_PASSWORD"'
mv nfs nfs.before-restore && tar -xzf /root/backups/openso/openso-<stamp>-nfs.tar.gz
docker compose start openso-server
```

**Rolling back a release:** pin the previous version in `docker-compose.yml` (`image: …:v0.2.1`) and run
`docker compose up -d`. If the newer version had applied a database migration, restore the backup taken
just before the swap as well; there are no down-migrations.

### Admin-driven deploy (update from the dashboard, on demand)

You don't have to wait for the nightly timer. The admin webapp's shard **Update** action (Shards → Shutdown
→ tick *Update*, or `POST /admin/shards/shutdown {update:true}`) now drives a real image deploy:

1. The server broadcasts the countdown to players and **saves all lots** (the normal graceful drain).
2. After the drain, `ToolRunServer.WriteDeployRequest` drops a `deploy.request` flag into the
   `./deploy-trigger` volume (config key `serverDeployTriggerDir`: `/deploy-trigger`).
3. A host-side **systemd path-unit** sees the flag and runs `openso-deploy.sh` → `docker compose pull` +
   `up -d`, swapping the drained server onto the latest `:release` image (no-op if `:release` didn't move).

This replaces FreeSO's dead watchdog/server-zip self-update (the container can't update itself — no Docker
socket is mounted, by design). Install the watcher once on the box:

```bash
# from the repo root on the box (adjust paths in the unit files if you cloned elsewhere than /root/OpenSO)
chmod +x docker/openso-deploy.sh
sudo cp docker/systemd/openso-deploy.path docker/systemd/openso-deploy.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now openso-deploy.path
systemctl status openso-deploy.path               # confirm it's watching
```

Recreate the container once (`docker compose up -d openso-server`) after pulling these changes so the new
`./deploy-trigger` volume + `serverDeployTriggerDir` config take effect. Watch a deploy with
`journalctl -u openso-deploy.service -f`.

To **force** a plain restart (no image swap) off-schedule, use the same dialog with *Restart* instead.

### Client updates (through the launcher)

Clients are updated by the OpenSO Launcher, not in-game: at login a client whose `version.txt` differs
from the version the shard advertises hands off to the launcher. The advertised version tracks the running
server automatically (the server writes its own `version.txt` into `fso_shards` on every boot), so never
set it by hand, and publish the GitHub Release together with the image it matches. The `fso_updates` delta
chain is reconciled from GitHub Releases at UserApi startup (no admin step); `updateBranch` in
`docker/config.json` is only the label of that DB row, not a git branch. Details:
[Updates.md](../Documentation/Updates.md) and [update-manifest.md](../Documentation/update-manifest.md).

---

## 9c. TLS game networking (encrypted game traffic)

Since v0.3.0 the game transport supports TLS 1.2/1.3 directly on the Aries ports. A host is opted
in per-address: any `public_host` (config or `fso_shards` row) of the form `tls://host:port` makes
clients connect encrypted; plain `host:port` values keep the legacy plaintext path. With a
`certificate` configured the server dual-binds — TLS on the configured port (xx100) and plaintext
on port+1 (xx101) — so older clients keep working while they update.

The certificate is the same Let's Encrypt one Caddy already maintains: the Caddyfile serves a
trivial site for `{$GAME_DOMAIN}` purely so Caddy obtains/renews the cert, and
`openso-cert-sync.sh` exports it as the passwordless `certs/game.pfx` the game server loads
(mounted read-only at `/app/certs`). The PFX carries the full chain — verify with
`openssl s_client -connect game.openso.org:33100` (expect `Verify return code: 0 (ok)`).

Enable it:

1. Make sure `game.openso.org` (or your `GAME_DOMAIN`) is DNS-only → the box, and the box runs a
   v0.3.0+ image (older clients are steered through the update flow before they ever read the
   tls:// host, so no flag day is needed).
2. `./openso-cert-sync.sh` once (exports the PFX; restarts the server if the cert changed).
3. In `config.json`, set on each city/lot block: `"certificate": "certs/game.pfx"` and
   `"public_host": "tls://game.openso.org:33100"` (34100 for lots). Leave `internal_host` plain —
   the lot↔city link is loopback inside the box.
4. `docker compose up -d openso-server`, confirm the log shows `Listening on 0.0.0.0:33100 with
   TLS` plus the plain xx101 lines.
5. Point the shard at TLS:
   `UPDATE fso_shards SET public_host='tls://game.openso.org:33100' WHERE shard_id=1;`
6. Keep the PFX fresh across LE renewals (~every 60 days) — install the daily sync timer:

```bash
# from the repo root on the box (adjust paths in the unit files if you cloned elsewhere than /root/OpenSO)
chmod +x docker/openso-cert-sync.sh
sudo cp docker/systemd/openso-cert-sync.service docker/systemd/openso-cert-sync.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now openso-cert-sync.timer
systemctl list-timers openso-cert-sync.timer      # confirm next run (~04:30 UTC)
```

The sync is a no-op while the cert is unchanged; on renewal it re-exports the PFX and restarts the
game server once (players get the standard reconnect flow). To back out of TLS entirely, revert the
`public_host` values and shard row to plain `host:33101` form — the plaintext listeners never left.

---

## 10. Go-live checklist

- [ ] DNS: `api`/`game` DNS-only → box; `openso.org` → Pages; HTTPS enforced.
- [ ] Firewall: 80/443 + the six game ports open; 3306/9000 NOT public.
- [ ] `.env` + `config.json` secrets changed off the defaults; SMTP creds real; SPF/DKIM set.
- [ ] TSO files mounted; `tuning.dat` present at `/game/TSOClient/`.
- [ ] `https://api.openso.org/cityselector/app/InitialConnectServlet` responds.
- [ ] Register a test account → verification email arrives → confirm → log in with the client.
- [ ] One account promoted to admin.

---

## 11. Admin webapp (admin.openso.org)

The admin UI is the AngularJS SPA in `TSOClient/FSO.Server/Admin/`. It's a **standalone static bundle** —
the API server does not serve it — so you build it and host it anywhere over HTTPS. It talks to the
`/admin/*` endpoints; you log in with an account that has `is_admin=1`. From it you can **force** a
restart/update, schedule shutdowns, manage users/shards/hosts, and generate client updates.

**Build it** (old toolchain — Node 20 via nvm; builds "with complaining"):
```bash
cd TSOClient/FSO.Server/Admin
npm install
npm install -g bower && bower install
npm run start            # gulp build → outputs to dist/
```
The default API URL is already set to `https://api.openso.org` (`src/app/login/login.controller.js`); it's
also editable on the login form.

**Server side (already wired in this repo, ships in the next image):** `https://admin.openso.org` is added
to the `AdminAppPolicy` CORS origins (`FSO.Server.Api.Core/Startup.cs`). That policy uses
`AllowCredentials()`, so the admin origin must be listed explicitly — a wildcard won't work. If you host the
admin UI on a *different* hostname, add it there too and redeploy.

**Host it** — cleanest is a second Caddy site on the box (same auto-TLS as the API). Copy `dist/` to the box
(e.g. `/root/OpenSO/admin`), mount it into the Caddy container, and add to the `Caddyfile`:
```
admin.openso.org {
    encode zstd gzip
    root * /srv/admin
    try_files {path} /index.html
    file_server
}
```
Add a `./admin:/srv/admin:ro` volume to the `caddy` service in `docker-compose.yml`, point a **DNS-only**
`admin.openso.org` A record at the box (so Caddy can issue the cert), and `docker compose up -d caddy`.
(Alternatives: a GitHub Pages repo with `admin.openso.org` as its custom domain; both still need the CORS
origin above.)

**Log in:** open `https://admin.openso.org`, enter your admin username + password, API URL
`https://api.openso.org`. Auth posts to `/admin/oauth/token`, which **rejects non-admins** — make sure your
account is promoted (`UPDATE fso_users SET is_admin=1, is_moderator=1 WHERE username='osab';`).

---

## Notes

- **Updates** are wired (§9b): the box auto-updates to the latest `:release` image nightly, and clients
  that are behind the shard-advertised version are updated by the OpenSO Launcher from GitHub Releases
  (no admin update-generator step required).
- **Backups:** the `mariadb_data` volume (DB) and `docker/nfs/` (lots/objects) are your state.
  `openso-backup.sh` dumps both nightly and before every image swap (see "Backups" above).
- **Constraints (from the brief):** no cash donations, never redistribute TSO/copyrighted assets (hosts
  supply their own), keep the build open-source (MPL).
