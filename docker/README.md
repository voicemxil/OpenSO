# OpenSO Server Docker Setup

Runs the OpenSO server and MariaDB database via Docker Compose. This is the quick/local-dev version —
for the full from-zero public deployment (DNS, HTTPS, email verification, auto-update), see
[`docker/DEPLOY.md`](DEPLOY.md).

## Usage

Run from the repository root:

```bash
docker compose -f docker/docker-compose.yml pull   # fetch the prebuilt server image + mariadb + caddy
docker compose -f docker/docker-compose.yml up -d
```

The server image is built by CI and published to GHCR (`ghcr.io/voicemxil/openso-server`) — the compose
file pulls it rather than building locally, so there's no `--build` step.

Stop the server:

```bash
docker compose -f docker/docker-compose.yml down
```

## Configuration

Box-local config (`docker/config.json`, `docker/.env`, `docker/docker-compose.override.yml`) is kept out of
git; copy `docker/config.example.json` to `docker/config.json` and edit your copy. What each file does, the
required values (`secret`, `public_host`, database password) and the TSO client path are documented in
[`DEPLOY.md` section 4](DEPLOY.md).

## What's Running

- **OpenSO server** (compose service `openso-server`) - Game server on ports 9000 (API), 33100-33101 (city), 34100-34101 (lots), 35100-35101 (tasks)
- **MariaDB 11** - Database with persistent storage in a Docker volume
- **Caddy** - HTTPS reverse proxy in front of the API (see `docker/Caddyfile`)

The database is automatically initialized on first run.

## Requirements

- The Sims Online client files
- Ports 9000, 33100-33101, 34100-34101, 35100-35101 available
