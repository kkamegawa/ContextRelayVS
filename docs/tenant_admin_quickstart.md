# ContextRelay for Visual Studio Tenant Admin Quickstart

Use this guide to create or validate the Microsoft Entra app registration required by ContextRelay for Visual Studio.

ContextRelay signs in as a **public client** with **delegated Microsoft Graph permissions**. It supports **work or school accounts only**. Personal Microsoft accounts are not supported.

## 1. What you need

- A Microsoft Entra tenant where you can create or manage app registrations
- A work or school account that can grant consent, or a tenant admin who can grant admin consent
- Visual Studio 2026 18.12 or later with the ContextRelay VSIX installed

## 2. Register the application

1. Open **Microsoft Entra admin center** > **Applications** > **App registrations**.
2. Select **New registration**.
3. Enter an application name such as `ContextRelayVS`.
4. Choose the supported account type:
   - **Single tenant** if the extension is only for your organization
   - **Multitenant (organizations only)** if users will sign in from multiple Entra tenants
5. Complete the registration and copy the **Application (client) ID**.

## 3. Enable public-client sign-in

1. Open the app registration.
2. Go to **Authentication**.
3. Enable the setting for **public client / mobile and desktop flows**.
4. Save the change.

ContextRelay uses MSAL.NET with the default public-client redirect flow (`WithDefaultRedirectUri()`), so no custom confidential-client secret is required.

## 4. Add Microsoft Graph delegated permissions

Open **API permissions** > **Add a permission** > **Microsoft Graph** > **Delegated permissions**, then add the permissions that match the features you want to enable.

| Feature | Required delegated permissions |
|---|---|
| Base sign-in | `User.Read` |
| Mail search | `Mail.Read` |
| Teams search | `Chat.Read`, `ChannelMessage.Read.All` |
| SharePoint / OneDrive retrieval | `Files.Read.All`, `Sites.Read.All` |
| Connectors | `ExternalItem.Read.All` |
| Plain Copilot chat and `/ask` context chat preview | `Mail.Read`, `Sites.Read.All`, `People.Read.All`, `OnlineMeetingTranscript.Read.All`, `Chat.Read`, `ChannelMessage.Read.All`, `ExternalItem.Read.All` |
| `/workiq` Work IQ queries | `api://workiq.svc.cloud.microsoft/WorkIQAgent.Ask` |
| `/embedded` SharePoint Embedded search (opt-in, preview) | `FileStorageContainer.Selected` |

Notes:

- ContextRelay requests `FileStorageContainer.Selected` in a separate token the first time `/embedded` runs, so missing consent affects only `/embedded`. The permission alone grants no content access; see [section 8](#8-sharepoint-embedded-search-optional-preview).
- Some permissions overlap across features; duplicates do not matter.
- If you leave **Enable chat preview** off, you do not need the extra Copilot chat preview permissions.
- `offline_access`, `openid`, and `profile` are requested by MSAL during sign-in and do not need to be added as Microsoft Graph API permissions.

## 4b. Add Work IQ delegated permission (optional, required for `/workiq`)

`WorkIQAgent.Ask` is **not** a Microsoft Graph permission. It belongs to the separate Work IQ resource endpoint used by `/workiq`.

1. Provision the Work IQ service principal in your tenant if it does not already exist:

   ```http
   POST https://graph.microsoft.com/v1.0/servicePrincipals
   Content-Type: application/json

   {
     "appId": "fdcc1f02-fc51-4226-8753-f668596af7f7"
   }
   ```

2. In **Microsoft Entra admin center** > **App registrations** > your ContextRelay app > **API permissions** > **Add a permission** > **APIs my organization uses**, search for **Work IQ**.
3. Add the delegated permission **WorkIQAgent.Ask**.
4. Grant tenant admin consent.

Users also need a **Microsoft 365 Copilot license** before `/workiq` queries can succeed.

## 5. Grant tenant consent

After adding permissions:

1. Stay on **API permissions**.
2. Select **Grant admin consent** if your tenant requires admin approval for one or more delegated permissions.
3. Confirm consent status is granted for the permissions you plan to use.

If admin consent is not granted where required, sign-in can fail with errors such as `AADSTS65001` or `AADSTS65002`.

## 6. Configure ContextRelay in Visual Studio

Open **Tools** > **Options** > **ContextRelay** > **General** and, in the **Authentication** category, set:

- **Client ID**: the Entra application (client) ID from the app registration
- **Tenant ID**: a tenant GUID or an authority segment such as `organizations`

Recommended values:

| Scenario | Tenant ID |
|---|---|
| One organization only | Your tenant GUID |
| Multiple work/school tenants | `organizations` |

The token cache is stored at:

```text
%LocalAppData%\ContextRelayVS\msal.cache
```

## 7. Validate the setup

1. Open the ContextRelay tool window.
2. Sign in when prompted.
3. Run a simple command such as `/mail test` or `/all test`.
4. If you enabled chat preview, also test a plain chat message and `/ask summarize`.
5. If you granted `WorkIQAgent.Ask`, also test `/workiq What meetings do I have today?`.
6. Follow the broader host validation steps in [e2e_checklist.md](e2e_checklist.md).

## 8. SharePoint Embedded search (optional, preview)

`/embedded <query>` returns text extracts from one configured SharePoint Embedded container type through the Microsoft 365 Copilot Retrieval API. The query is ordinary natural language of up to 1,500 characters. The command is off by default, is never part of `/all`, and never falls back to another source.

### 8.1 Limitations

- The `sharePointEmbedded` data source of the Retrieval API and its billing are in **preview**.
- Search works only in the **Global** cloud.
- Only the **owning application** of a container type can grant another application access to it. ContextRelay settings identify a target; they do not grant access. Search of a **Microsoft-owned Loop** container type is not promised to work: content in a container type that you do not own stays out of reach unless its owner supports and grants the integration.

### 8.2 Prerequisites

All of the following are required.

| Requirement | Who provides it |
|---|---|
| Delegated Microsoft Graph permission `FileStorageContainer.Selected` on **your own** app registration (the client ID configured in ContextRelay). Microsoft documents that the delegated permission does not require admin consent; your tenant's consent policy can still require approval. | App registration owner or tenant admin |
| A **container type application grant** for that client ID, with at least the delegated permission `readContent` | Owning application of the container type ([section 8.4](#84-register-the-container-type-grant)) |
| **User access** to the containers. Results are limited to content the signed-in user can access. | Container owner or manager |
| **Content discoverability** enabled for the container type | Container type owner and tenant governance |
| **Pay-as-you-go billing** configured for the container type. Retrieval requests are billed on the Copilot Studio message meter according to the container type's billing model. | Container type owner or consuming tenant, depending on the billing model |
| An initialized **semantic index**, which needs at least one Microsoft 365 Copilot licensed user in the tenant. Each querying user does not need an individual Copilot license for this data source. | Tenant admin |

References: [Add Microsoft 365 Copilot and agent experiences](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/build/agent-experiences), [Plan authentication and permissions](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/plan/authentication-permissions), and [Retrieval API](https://learn.microsoft.com/en-us/microsoft-365/copilot/extensibility/api/ai-services/retrieval/copilotroot-retrieval).

### 8.3 Enable the feature in Visual Studio

1. Confirm that **Cloud environment** on **Tools** > **Options** > **ContextRelay** > **General** is **Global**.
2. Open **Tools** > **Options** > **ContextRelay** > **SharePoint Embedded**.
3. Select **Enable SharePoint Embedded search**.
4. Select **Add**, enter a unique **Display name** (up to 64 characters) and the **Container type ID** (a GUID supplied by the container type owner), keep **Enable this source** selected, and save the source.
5. Select **OK**.

With one enabled source, `/embedded` uses it. With several, ContextRelay asks you to choose a display name.

Pinned Embedded extracts are stored in the local shared store and can be written to handoff documents under the configured **Output Directory** (default: `.contextrelay/`). Add the configured Output Directory to the `.gitignore` of each repository where you use ContextRelay, and do not commit handoff documents or extracts.

### 8.4 Register the container type grant

The owning application of the container type performs this step; ContextRelay does not. If you do not own the container type, ask its owner.

- The owning application needs the Microsoft Graph permission `FileStorageContainerTypeReg.Selected` with admin consent in the consuming tenant, and a service principal in that tenant.
- A delegated call must be made by a SharePoint Embedded Administrator or Global Administrator.
- The bearer token must be a delegated Microsoft Graph token issued to the **owning application** for the consuming tenant. The default Azure CLI token belongs to a different application and does not work for this.
- The examples never replace the registration. They read its owner and the application grant list, including all result pages, to find the grant for your client ID, and then change only that grant through its per-application endpoint. Grants of other applications are not sent.
- If your grant exists, a `PATCH` sends only `delegatedPermissions`: the existing values without `none`, plus `readContent` unless `readContent` or `full` is already present. If that changes nothing, no request is sent.
- If your grant does not exist, a `PUT` on your application's grant endpoint creates it with delegated `readContent` and application `none`.
- The examples only preview the request. They send it only when `SPE_APPLY` is exactly `YES`. Review the preview with the container type owner first, and make sure nobody else is changing your application's grant at the same time.
- A change can take up to one hour to propagate.

Requirements: Bash with `curl` 7.76 or later and `jq`, or PowerShell 7.1 or later.

Set the values in your current shell, replacing every angle-bracket placeholder. `<MICROSOFT_GRAPH_V1_BASE_URL>` is the Microsoft Graph v1.0 base address of the Global cloud. Enter the token at the prompt; never put it in a command line, a file, or the repository.

Bash:

```bash
export GRAPH_BASE_URL='<MICROSOFT_GRAPH_V1_BASE_URL>'
export CONTAINER_TYPE_ID='<CONTAINER_TYPE_ID>'
export OWNER_APP_ID='<CONTAINER_TYPE_OWNER_APP_ID>'
export CONTEXTRELAY_APP_ID='<CONTEXTRELAY_APP_ID>'
read -rsp 'Owning-app delegated Graph token: ' OWNER_APP_GRAPH_ACCESS_TOKEN && export OWNER_APP_GRAPH_ACCESS_TOKEN
```

PowerShell 7:

```powershell
$env:GRAPH_BASE_URL = '<MICROSOFT_GRAPH_V1_BASE_URL>'
$env:CONTAINER_TYPE_ID = '<CONTAINER_TYPE_ID>'
$env:OWNER_APP_ID = '<CONTAINER_TYPE_OWNER_APP_ID>'
$env:CONTEXTRELAY_APP_ID = '<CONTEXTRELAY_APP_ID>'
$env:OWNER_APP_GRAPH_ACCESS_TOKEN = Read-Host -MaskInput -Prompt 'Owning-app delegated Graph token'
```

Preview, and apply when approved. Plain HTTP is accepted only for a `localhost` test endpoint.

Bash:

<!-- spe-grant:bash -->

```bash
(
set -euo pipefail
: "${GRAPH_BASE_URL:?Set the Microsoft Graph v1.0 base address}"
: "${CONTAINER_TYPE_ID:?Set the target container type ID}"
: "${OWNER_APP_ID:?Set the owning application ID}"
: "${CONTEXTRELAY_APP_ID:?Set the ContextRelay application ID}"
: "${OWNER_APP_GRAPH_ACCESS_TOKEN:?Acquire an owning-app delegated Graph token}"

guid_pattern='^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
for name in CONTAINER_TYPE_ID OWNER_APP_ID CONTEXTRELAY_APP_ID; do
  [[ "${!name}" =~ $guid_pattern ]] || { echo "$name must be a GUID." >&2; exit 1; }
done
https_pattern='^https://[^/@[:space:]<>]+(/[^[:space:]<>]*)?$'
http_localhost_pattern='^http://localhost(:[0-9]+)?(/[^[:space:]<>]*)?$'
if [[ "$GRAPH_BASE_URL" == *\\* || "$GRAPH_BASE_URL" == *$'\n'* || "$GRAPH_BASE_URL" == *$'\r'* ]] ||
   [[ ! "$GRAPH_BASE_URL" =~ $https_pattern && ! "$GRAPH_BASE_URL" =~ $http_localhost_pattern ]]; then
  echo "GRAPH_BASE_URL must be an HTTPS address or an HTTP localhost address with an optional numeric port." >&2
  exit 1
fi

graph_base="${GRAPH_BASE_URL%/}"
registration_url="${graph_base}/storage/fileStorage/containerTypeRegistrations/${CONTAINER_TYPE_ID}"
grants_url="${registration_url}/applicationPermissionGrants"
curl_graph() {
  # The token is passed on standard input so that it never appears in the process list.
  printf 'header = "Authorization: Bearer %s"\n' "$OWNER_APP_GRAPH_ACCESS_TOKEN" |
    curl --silent --show-error --fail-with-body --config - "$@"
}

current=$(curl_graph "$registration_url")
jq --exit-status --arg owner "$OWNER_APP_ID" \
  '(.owningAppId // "" | ascii_downcase) == ($owner | ascii_downcase)' <<<"$current" >/dev/null || {
  echo "The registration is not owned by OWNER_APP_ID; refusing to continue." >&2
  exit 1
}

all_grants='[]'
page_url="$grants_url"
while [[ -n "$page_url" ]]; do
  if [[ "$page_url" != "$grants_url" && "$page_url" != "$grants_url"\?* ]]; then
    echo "The grant-list nextLink is outside the expected Graph collection; refusing to send the token." >&2
    exit 1
  fi
  page=$(curl_graph "$page_url")
  page_grants=$(jq -ce 'if (.value | type) != "array"
    then error("Grant-list response is missing its value array; refusing to continue.")
    else .value end' <<<"$page")
  all_grants=$(jq -cn --argjson old "$all_grants" --argjson new "$page_grants" '$old + $new')
  page_url=$(jq -j '.["@odata.nextLink"] // empty' <<<"$page")
done

plan=$(jq -cn --arg app "$CONTEXTRELAY_APP_ID" --argjson grants "$all_grants" '
  if any($grants[]; (type != "object") or ((.appId | type) != "string") or (.appId == ""))
  then error("A permission grant has no application ID; refusing to continue.")
  else
    ($app | ascii_downcase) as $target
    | [$grants[] | select((.appId | ascii_downcase) == $target)] as $own
    | if ($own | length) == 0 then
        {action: "create", method: "PUT",
         body: {delegatedPermissions: ["readContent"], applicationPermissions: ["none"]}}
      elif ($own | length) > 1 or ($own[0].delegatedPermissions | type) != "array" then
        error("Your application grant is incomplete or listed more than once; refusing to continue.")
      else
        $own[0].delegatedPermissions as $existing
        | ($existing - ["none"]
           | if any(.[]; . == "readContent" or . == "full") then . else . + ["readContent"] end) as $wanted
        | if $wanted == $existing then {action: "none"}
          else {action: "update", method: "PATCH", body: {delegatedPermissions: $wanted}} end
      end
  end')

action=$(jq -j '.action' <<<"$plan")
if [[ "$action" == "none" ]]; then
  echo "No change: your application grant already allows reading content. No request was sent."
  exit 0
fi
method=$(jq -j '.method' <<<"$plan")
body=$(jq -cj '.body' <<<"$plan")
grant_url="${grants_url}/${CONTEXTRELAY_APP_ID}"

echo "Preview (${action}): ${method} ${grant_url}"
jq . <<<"$body"
if [[ "${SPE_APPLY:-NO}" == "YES" ]]; then
  curl_graph --request "$method" --header 'Content-Type: application/json' --data-binary "$body" \
    "$grant_url" | jq .
else
  echo "Preview only. After owner review, rerun with SPE_APPLY=YES to send this request."
fi
)
```

PowerShell 7:

<!-- spe-grant:powershell -->

```powershell
& {
    $ErrorActionPreference = 'Stop'
    foreach ($name in 'GRAPH_BASE_URL', 'CONTAINER_TYPE_ID', 'OWNER_APP_ID', 'CONTEXTRELAY_APP_ID', 'OWNER_APP_GRAPH_ACCESS_TOKEN') {
        if ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($name))) {
            throw "Set $name in the current process environment before running this example."
        }
    }
    $guidPattern = '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
    foreach ($name in 'CONTAINER_TYPE_ID', 'OWNER_APP_ID', 'CONTEXTRELAY_APP_ID') {
        if ([Environment]::GetEnvironmentVariable($name) -cnotmatch $guidPattern) {
            throw "$name must be a GUID."
        }
    }
    $httpsPattern = '^https://[^/@\s<>]+(?:/[^\s<>]*)?\z'
    $localhostHttpPattern = '^http://localhost(?::[0-9]+)?(?:/[^\s<>]*)?\z'
    if ($env:GRAPH_BASE_URL.Contains('\') -or
        ($env:GRAPH_BASE_URL -cnotmatch $httpsPattern -and
         $env:GRAPH_BASE_URL -cnotmatch $localhostHttpPattern)) {
        throw 'GRAPH_BASE_URL must be an HTTPS address or an HTTP localhost address with an optional numeric port.'
    }

    $graphBase = $env:GRAPH_BASE_URL.TrimEnd('/')
    $registrationUrl = "$graphBase/storage/fileStorage/containerTypeRegistrations/$($env:CONTAINER_TYPE_ID)"
    $grantsUrl = "$registrationUrl/applicationPermissionGrants"
    $headers = @{ Authorization = "Bearer $env:OWNER_APP_GRAPH_ACCESS_TOKEN" }

    $current = Invoke-RestMethod -Method Get -Uri $registrationUrl -Headers $headers
    if ($current.owningAppId -ne $env:OWNER_APP_ID) {
        throw 'The registration is not owned by OWNER_APP_ID; refusing to continue.'
    }

    $own = @()
    $next = $grantsUrl
    while ($next) {
        if ($next -cne $grantsUrl -and -not $next.StartsWith("$($grantsUrl)?", [StringComparison]::Ordinal)) {
            throw 'The grant-list nextLink is outside the expected Graph collection; refusing to send the token.'
        }
        $page = Invoke-RestMethod -Method Get -Uri $next -Headers $headers
        if ($page.value -isnot [array]) {
            throw 'Grant-list response is missing its value array; refusing to continue.'
        }
        foreach ($grant in $page.value) {
            if ($grant.appId -isnot [string] -or $grant.appId -eq '') {
                throw 'A permission grant has no application ID; refusing to continue.'
            }
            if ($grant.appId -eq $env:CONTEXTRELAY_APP_ID) {
                $own += $grant
            }
        }
        $next = $page.'@odata.nextLink'
    }

    if ($own.Count -eq 0) {
        $action = 'create'
        $method = 'PUT'
        $change = [ordered]@{ delegatedPermissions = @('readContent'); applicationPermissions = @('none') }
    }
    elseif ($own.Count -gt 1 -or $own[0].delegatedPermissions -isnot [array]) {
        throw 'Your application grant is incomplete or listed more than once; refusing to continue.'
    }
    else {
        $existing = @($own[0].delegatedPermissions)
        $wanted = @($existing | Where-Object { $_ -cne 'none' })
        if ($wanted -cnotcontains 'readContent' -and $wanted -cnotcontains 'full') {
            $wanted += 'readContent'
        }
        if (($wanted -join ',') -ceq ($existing -join ',')) {
            Write-Output 'No change: your application grant already allows reading content. No request was sent.'
            return
        }
        $action = 'update'
        $method = 'PATCH'
        $change = @{ delegatedPermissions = $wanted }
    }
    $body = $change | ConvertTo-Json -Depth 5
    $grantUrl = "$grantsUrl/$($env:CONTEXTRELAY_APP_ID)"

    Write-Output "Preview ($action): $method $grantUrl"
    Write-Output $body
    if ($env:SPE_APPLY -ceq 'YES') {
        Invoke-RestMethod -Method $method -Uri $grantUrl -Headers $headers `
            -ContentType 'application/json' -Body $body | ConvertTo-Json -Depth 5
    }
    else {
        Write-Output 'Preview only. After owner review, rerun with SPE_APPLY=YES to send this request.'
    }
}
```

To apply an approved preview, set `SPE_APPLY` and run the same example again. Afterwards, clear it and the token.

Bash:

```bash
export SPE_APPLY=YES
# Run the preview/apply example again, then:
unset SPE_APPLY OWNER_APP_GRAPH_ACCESS_TOKEN
```

PowerShell 7:

```powershell
$env:SPE_APPLY = 'YES'
# Run the preview/apply example again, then:
Remove-Item Env:SPE_APPLY, Env:OWNER_APP_GRAPH_ACCESS_TOKEN
```

References: [Register application permissions](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/build/register-application-permissions), [Get registration](https://learn.microsoft.com/en-us/graph/api/filestoragecontainertyperegistration-get?view=graph-rest-1.0), [List applicationPermissionGrants](https://learn.microsoft.com/en-us/graph/api/filestoragecontainertyperegistration-list-applicationpermissiongrants?view=graph-rest-1.0), [Create fileStorageContainerTypeAppPermissionGrant](https://learn.microsoft.com/en-us/graph/api/filestoragecontainertyperegistration-post-applicationpermissiongrants?view=graph-rest-1.0), and [Update fileStorageContainerTypeAppPermissionGrant](https://learn.microsoft.com/en-us/graph/api/filestoragecontainertypeapppermissiongrant-update?view=graph-rest-1.0).

## 9. Read-only SPE MCP for development

The repository configures Microsoft's [SharePoint Embedded MCP server](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/build/sharepoint-embedded-mcp-server) (preview) as a development aid. It is pinned to `@microsoft/spe-mcp@0.2.0-alpha.4` and started with `--read-only --tools readOnly`. The ContextRelay extension does not use it and does not need it.

### 9.1 Prerequisites

- **Node.js** 22, 24 or 26 (the range declared by the pinned package), with `node` and `npx` on `PATH`. `npx` downloads the package on first use.
- To query a tenant, an **Azure CLI** sign-in. The configurations pass no client ID, so the server runs in its bootstrap mode and uses the existing Azure CLI session. The read tools can then see what that signed-in identity can see, so check which tenant and account are active before you enable them. Starting the server and listing its tools needs no sign-in.

### 9.2 Client configuration

| Client | Configuration | State directory |
|---|---|---|
| VS Code, and Visual Studio (not verified, see [section 9.4](#94-enable-the-tools-in-visual-studio)) | `.vscode/mcp.json` | `~/.spe-mcp/contextrelayvs-vscode` |
| Claude Code | `.mcp.json` through `scripts/spe-mcp.cjs` | `~/.spe-mcp/contextrelayvs-claude-code` |
| GitHub Copilot CLI | `.mcp.json` through `scripts/spe-mcp.cjs` | `~/.spe-mcp/contextrelayvs-copilot-cli` |
| Codex | `.codex/config.toml` | `~/.spe-mcp/contextrelayvs-codex` |

The state directory holds the token cache and setup state. The server itself expands a leading `~/` to the user profile directory. The `contextrelayvs-` prefix keeps this repository apart from the VS Code extension repository. Server instances that share a directory can overwrite each other's cached authentication and setup state. Visual Studio documents that it reads `.vscode\mcp.json`; if it starts the server from that file, it shares the directory with VS Code, so do not run the server from both at the same time.

Claude Code and GitHub Copilot CLI both read `.mcp.json`, so the launcher selects the directory: it uses the Claude Code directory when `CLAUDE_PROJECT_DIR` is set and the Copilot CLI directory otherwise. It writes the selected client and directory to standard error, which appears in the client's MCP server log. The launcher path is relative, so start the client from the repository root. See the [Claude Code MCP documentation](https://code.claude.com/docs/en/mcp) and the [GitHub Copilot CLI MCP documentation](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-mcp-servers).

Do not put credentials or tenant IDs in these files, and never commit server state.

### 9.3 Tools

With this configuration the server lists these tools, each marked read-only: `status_get`, `container_type_list`, `container_type_get`, `container_type_owners_list`, `container_type_app_grants_list`, `container_type_registration_get`, `container_type_registration_list`, `container_list`, `container_get`, `container_deleted_list`, `content_search`, `content_file_preview`, `billing_check`, `azure_subscriptions_list`, `azure_resource_groups_list`, `docs_search` and `docs_fetch`.

The server keeps access to file content off until it is granted separately, and the tool that grants it is not part of this read-only set. `content_search` and `content_file_preview` therefore report that content access is not enabled when the state directory has no such grant.

### 9.4 Enable the tools in Visual Studio

Visual Studio 2022 version 17.14 or Visual Studio 2026 is required. See [Use MCP servers in Visual Studio](https://learn.microsoft.com/en-us/visualstudio/ide/mcp-servers).

1. Open `ContextRelayVS.sln`.
2. In GitHub Copilot Chat, select **Agent** mode.
3. Open the **Tools** picker and select the `spe` server's tools. Visual Studio leaves MCP tools disabled until you enable them.
4. If Visual Studio asks you to trust a new or changed server, review the command and arguments before you accept.

Visual Studio looks for solution configurations in `.vs\mcp.json`, `.mcp.json` and `.vscode\mcp.json`, among other locations, and documents `servers` as the root key. The repository's `.mcp.json` uses the `mcpServers` root key that Claude Code and GitHub Copilot CLI expect.

The following behavior is **not verified** in Visual Studio:

- whether the `mcpServers` file causes an error or a second `spe` registration;
- which configuration file Visual Studio uses, and which state directory results, including if it starts the server from `.mcp.json`;
- whether the server starts and its tools appear as described above.

Check the server list and the MCP output log. The log line `Data directory:` shows the state directory in use.

## 10. Troubleshooting

### Missing client ID

If ContextRelay reports that `contextRelay.auth.clientId` is missing, fill in the **Authentication** category of the **General** options page before retrying sign-in.

### Consent or permission failures

If you see `AADSTS65001`, `AADSTS65002`, a Graph permission error, or `/workiq` returns `403 Forbidden`:

- verify the required delegated permissions were added
- verify admin consent was granted where your tenant requires it
- verify the enabled ContextRelay features match the permissions granted
- verify Work IQ users have a Microsoft 365 Copilot license

### Broker or interactive sign-in failures

ContextRelay uses **MSAL.NET** with the **Windows Account Manager (WAM)** broker. If interactive sign-in fails:

- confirm the machine can show the Windows account picker
- confirm the signed-in account is a work or school account
- confirm the tenant and supported account type match your registration

### Personal Microsoft accounts

Personal Microsoft accounts are not supported. Use an Entra ID work or school account.
