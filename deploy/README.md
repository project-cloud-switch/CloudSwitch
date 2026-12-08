# Yandex Cloud demo CD

Single Linux x86-64 VM, Docker Compose v2 (with `up --wait`), Python 3, OpenSSL and curl. No Kubernetes. Use a dedicated VM with a static public IP, SSH key login, at least 2 vCPU / 4 GB RAM (6 GB recommended), and outbound internet to container registries. Only SSH needs inbound access. Install Docker Engine and the Compose plugin and allow the deployment SSH user to use Docker (Docker access is root-equivalent).

## Enable the pipeline

1. Create or reuse the VM in Yandex Compute Cloud. Verify its SSH host key through a trusted source and authorize a dedicated deployment public key.
2. In GitHub repository **Settings → Secrets and variables → Actions**, add repository secrets:
   - `YC_HOST`: VM public IP or hostname.
   - `YC_USER`: VM SSH username (e.g. yc-user).
   - `YC_SSH_KEY`: private deployment SSH key.
   - `YC_KNOWN_HOSTS`: verified OpenSSH known_hosts entry for that host.
3. Set repository variable `YC_DEPLOY_ENABLED=true`.
4. Run the existing CI workflow on main (or push a change to main). On successful CI, CD builds and pushes API/Worker SHA-tagged images to GHCR, pulls them onto the VM, starts infrastructure, imports RabbitMQ topology, applies additive database migrations and starts the services. The API readiness endpoint must return success.

GHCR authentication uses the run's GitHub token; no long-lived registry token is stored on the VM. The VM must be able to reach GHCR and the other registries. If organizational package permissions block the push, grant the repository package-write access.

## Demonstrate

```sh
ssh -N -L 5080:127.0.0.1:5080 -L 8080:127.0.0.1:8080 yc-user@VM_IP
# In another terminal
curl http://localhost:5080/health/ready
```

API: http://localhost:5080; Keycloak: http://localhost:8080. The VM's application ports are bound to loopback, not exposed publicly. The tunnel also keeps the Keycloak issuer consistent. Use a trusted TLS reverse proxy/domain before exposing authenticated endpoints to the public internet.

Demo passwords are generated on first deploy and stored in the VM user's private `~/cloudswitch-deploy/.env`: `DEMO_PASSWORD` for developer, `DEMO_CLIENT_SECRET` for cloudswitch-dev, and `KEYCLOAK_PASSWORD` for admin. Do not commit or share this file. The VM directory and named volumes persist across releases. Do not run `down -v`; back up the database before schema changes. The demo shares the schema-owner DB login and uses Keycloak development mode; this is not a production-hardened deployment. Worker simulation remains enabled; real cloud failover and Notifications are not implemented.

## Inspect

On the VM:
```sh
cd ~/cloudswitch-deploy
docker compose --project-directory "$PWD" -p cloudswitch-demo --env-file .env --env-file .release -f deploy/compose.yaml ps
docker compose --project-directory "$PWD" -p cloudswitch-demo --env-file .env --env-file .release -f deploy/compose.yaml logs --tail 100 api worker
```

A failed deployment fails CD; it does not automatically roll back migrations or containers. Re-run CI after fixing the issue. No cloud resources are created by this workflow.
