# Deploy on Azure, step by step (and how to remove it)

Part of [section-16-capstone](../README.md).

The one-line `az containerapp up --source .` is tempting, but it quietly creates a container registry and a Log
Analytics workspace that keep billing after you forget them. These steps create only what the desk needs, in one
resource group you delete at the end. Run them from `section-16-capstone`:

```bash
RG=rg-desk-demo
LOC=eastus                                   # any region near you
ACR=deskdemo$RANDOM                          # lowercase letters and digits, unique across Azure

az extension add --name containerapp --upgrade
az group create -n $RG -l $LOC
az acr create -g $RG -n $ACR --sku Basic     # Basic is billed per day while it exists
az acr build -r $ACR -t desk-py:1 -f python/Dockerfile .

# An environment with no log workspace: log ingestion is the bill people forget
az containerapp env create -g $RG -n desk-env -l $LOC --logs-destination none

az containerapp create -g $RG -n desk --environment desk-env \
  --image $ACR.azurecr.io/desk-py:1 \
  --registry-server $ACR.azurecr.io --registry-identity system \
  --target-port 8000 --ingress external \
  --min-replicas 0 --max-replicas 1 --cpu 0.5 --memory 1.0Gi \
  --secrets desk-token=$DESK_TOKEN audit-key=$DESK_AUDIT_KEY idp-key="$(cat keys/idp-public.pem)" \
  --env-vars DESK_MODEL=local DESK_TOKEN=secretref:desk-token DESK_AUDIT_KEY=secretref:audit-key DESK_IDP_PUBLIC_KEY=secretref:idp-key

URL=https://$(az containerapp show -g $RG -n desk --query properties.configuration.ingress.fqdn -o tsv)
curl -s $URL/health
DESK_URL=$URL uv run --project python python/client.py   # fails at /login: a deployed desk has no stand-in sign-in
```

To try tickets against the deployed desk, make a token with `identity.py token` and send it as `X-User-Token`.
With `DESK_MODEL=local` and no Ollama behind it, the container has no model to call: policy questions still get the
article's own cited sentence, and every agent ticket goes to a person. To let Claude run the desk, add `--secrets anthropic-key=<your key>` and `--env-vars
DESK_MODEL=claude ANTHROPIC_API_KEY=secretref:anthropic-key`.

Check that no log workspace was created anyway. Some Azure commands and portal wizards add one on their own,
sometimes in a resource group you didn't make (often named `DefaultResourceGroup-…`), and it bills for every gigabyte
of logs it takes in:

```bash
az containerapp env show -g $RG -n desk-env --query properties.appLogsConfiguration -o json   # destination: none or null
az monitor log-analytics workspace list --query "[].{name:name, group:resourceGroup}" -o table  # expect nothing new
```

When you're done, delete everything:

```bash
az group delete -n $RG --yes
az group exists -n $RG                       # false
```

Run the workspace list once more, and check your cost view the next day.
