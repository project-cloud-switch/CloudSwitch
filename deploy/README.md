# CloudSwitch: Kubernetes on Yandex Cloud

Single Ubuntu 24.04 VM, K3s v1.34.3+k3s1; no managed Kubernetes, no SSH. The CD pipeline builds and pushes API, Worker, Notifications and Keycloak images, creates the labelled cloudswitch-demo instance only if absent, then sends rendered Kubernetes manifests to the existing node via Yandex metadata. Cloud-init installs K3s and the systemd release agent, which executes kubectl apply --server-side. The pipeline checks deployment rollouts and /health/ready for the release SHA. The original demo-resume instance is not changed.

Kubernetes manifests: deploy/k8s/workloads.json (standard Kubernetes List with Deployments, Services, PVCs, ConfigMap and NetworkPolicy). Runtime Secrets are rendered by CI, never committed. Local persistent storage is single-node only. Worker simulation only. API, Worker and Notifications run internally. The preview waits for Worker, Notifications, Jaeger and Prometheus. SignalR is cluster-only. Run the full log stack locally to stay within the VM memory budget.

Public demo endpoints: /, /release, /health/live, /health/ready, /openapi/v1.json. Other routes blocked by nginx; no public credentials or control-plane access. This is a course demo, not a production installation. No TLS. Node firewall blocks inbound traffic other than HTTP and pod access to metadata. The workflow temporarily transfers a short-lived IAM token for private registry pulls; it is a Kubernetes Secret, not the authorized private key, and expires. A dedicated pull-only identity is preferable for production. The CI workflow requests removal of release metadata after rollout. Stable demo passwords are derived from the authorized key; key rotation requires coordinated credential migration. A 10 GiB SSD and 4 GiB RAM are tight, subject to available YC quota and workload pressure. No deletion of old instances, data or registry images is automatic.

Local development remains unchanged. GitHub secret: YC_SERVICE_ACCOUNT_KEY. Pushes to ci/yc-vm-deploy run a live demo deployment. After merge, successful main CI deploys only when the repository variable YC_DEPLOY_ENABLED is true. When the tunnel is configured, verification checks the HTTPS dashboard release and API readiness through the tunnel. Static previews use the VM's HTTP address. Both modes require a matching K3s rollout marker.

## Minimal dashboard

Vanilla HTML/CSS/JS in deploy/frontend. The public Nginx preview serves the dashboard shell and health/OpenAPI only. To enable actual GET and POST /api/v1/deployments, configure both GitHub Secrets: CF_TUNNEL_TOKEN (the remotely managed Cloudflare Tunnel token) and CLOUDSWITCH_WEB_PASSWORD (a strong private password of at least 16 characters). Rerun CD, verify the tunnel is healthy, then switch only cloudswitch.vetoshkin.com to the tunnel's proxied CNAME and remove the temporary Flexible SSL rule. No origin port changes. The tunnel sidecar forwards to localhost:8080 inside the dashboard pod, where the gateway validates the private password and calls the unchanged API using its internal Keycloak service account. All signed-in operators share the isolated demo account; there is no multi-user browser login. No tokens are stored in browser persistence or committed. The gateway accepts only list and create, with NotifyOnly recovery and simulation traffic. Source endpoint allowlist and other validation remain enforced by the API. This creates a registered deployment, not actual infrastructure. Do not enable public writes or send credentials via the old Flexible SSL route. The dashboard uses an unpinned cloudflared image for this demo; pin a reviewed release for production.

## Cloud monitoring

On the HTTPS tunnel, open [/prometheus/query](https://cloudswitch.vetoshkin.com/prometheus/query)
and [/jaeger/](https://cloudswitch.vetoshkin.com/jaeger/). Use the username `demo` and
the existing dashboard password. Browser HTTP Basic credentials can remain cached after
the dashboard signs out. Close the private browser session to clear them. The gateway
does not forward credentials to the monitoring services. No public Kubernetes ports are needed.
