# Deploy

Part of [the capstone](../README.md).

> **These create cloud resources that cost money.** Use a scale-to-zero plan, set a budget alert first, keep every
> key in the platform's secret store, and delete the resources when you're done.

Never deploy the desk open to everyone. A deployed desk (`DESK_REQUIRE_TOKEN=1`, set in both Dockerfiles)
refuses to start without three secrets: `DESK_TOKEN` (every endpoint except `/health` needs
`Authorization: Bearer <token>`), `DESK_AUDIT_KEY` (the audit chain's key) and `DESK_IDP_PUBLIC_KEY` (the identity
provider's public key; with it set, the stand-in `/login` doesn't exist). It also refuses to start unless `DESK_MODEL`
is `claude` or `local`: a deployed desk never runs on the scripted test model. The containers run as an ordinary user,
not root. Build from the capstone folder:

```bash
cd section-16-capstone
uv run --project python python/identity.py keygen keys/   # stand-in provider keys; keys/ is in .gitignore
export DESK_TOKEN=$(openssl rand -hex 32) DESK_AUDIT_KEY=$(openssl rand -hex 32)
docker build -f python/Dockerfile -t desk .
docker run -p 127.0.0.1:8000:8000 -e DESK_MODEL=local -e DESK_TOKEN -e DESK_AUDIT_KEY -e DESK_IDP_PUBLIC_KEY="$(cat keys/idp-public.pem)" desk
uv run --project python python/identity.py token keys/idp-private.pem maya customer    # a token for maya
```

The C# image: `-f csharp/Dockerfile`, listening on 8080. Only the public key goes into the container. The private
key stays where you made it, the way a real identity provider keeps its own.

State is a SQLite file in `/app/state`. A container's own disk goes when the container does, and a scale-to-zero
service stops its container when it's quiet. For a demo that's fine. For customers, put the state in a managed
database (Azure SQL or Azure Database for PostgreSQL, Amazon RDS); `store.py` is the only file that talks to it.

| | Azure | AWS |
|---|---|---|
| Run the container | **Container Apps**, scale to zero (steps below) | **[ECS Express Mode](https://docs.aws.amazon.com/AmazonECS/latest/developerguide/express-service-overview.html)** on Fargate, or AgentCore Runtime. (App Runner [stopped taking new customers](https://aws.amazon.com/apprunner/) on 30 April 2026.) |
| Secrets: the API key, `DESK_TOKEN`, `DESK_AUDIT_KEY` | Container Apps secrets, or Key Vault | Secrets Manager |
| Customer sign-in; the desk keeps only the public key | Entra ID (Entra Agent ID for the agent) | Cognito; Bedrock AgentCore Identity |
| State | Azure SQL or Azure Database for PostgreSQL | Amazon RDS |
| The audit log, write-once | [Blob immutable storage](https://learn.microsoft.com/en-us/azure/storage/blobs/immutable-storage-overview) | [S3 Object Lock](https://docs.aws.amazon.com/AmazonS3/latest/userguide/object-lock.html) |
| The kill switch | an [App Configuration feature flag](https://learn.microsoft.com/en-us/azure/azure-app-configuration/concept-feature-management) | an [AppConfig feature flag](https://docs.aws.amazon.com/appconfig/latest/userguide/what-is-appconfig.html) |
| Claude without leaving the cloud | Claude in **Microsoft Foundry** | Claude in **Amazon Bedrock** |

### On Azure, step by step (and how to remove it)

The one-line `az containerapp up --source .` is tempting, but it quietly creates a container registry and a Log
Analytics workspace that keep billing after you forget them. The guide creates only what the desk needs, in one
resource group, with no log workspace, checks that none appeared anyway, and deletes everything at the end:
[deploy on Azure, step by step](deploy-on-azure.md).

Next, a look inside that one container ([where each part runs](where-each-part-runs.md)): four different jobs share it,
and only one of them should hold a key.
