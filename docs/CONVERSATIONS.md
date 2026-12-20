# Using conversation approvals

Start with synthetic values and an isolated broker home. Set `CB_RESOURCE_CONFIG` to an absolute path to a private copy of [the demo registry](../examples/conversation-profiles.json). Start the broker and UI as described in the [README](../README.md). Open the Vault section and import a synthetic value for `demo/prod/read/token` with owner `demo`. The demo workload only checks that GH_TOKEN is present. It makes no network requests.

## One paired client, two conversations

Use an administrative terminal with CB_ADMIN_TOKEN. The following commands print credentials. Do not copy their output into a conversation or build log.

```powershell
dotnet run --project src/CredentialBroker.Cli -- client pair demo-client
dotnet run --project src/CredentialBroker.Cli -- client bind demo-client conversation-a
dotnet run --project src/CredentialBroker.Cli -- client bind demo-client conversation-b
```

Launch a separate MCP process for each conversation. Use CB_CLIENT_ID=demo-client in both and inject the corresponding **bind** result as CB_CLIENT_TOKEN in each. Never provide the admin token to MCP. Dedicated tokens expire after 24 hours or broker restart. Each bind produces a distinct scope, including repeated binds with the same label. The original paired token remains available for single-use grants. Client revocation cancels all scopes.

1. Call `broker_help`, then `profiles_list`. Select the unique resource ID `demo/prod/read`. The profile name `read` is shared across environments.
2. Open a session for project `demo`. Omit the conversation label or provide the matching ID. Verify `verifiedConversation` is true.
3. Request `process.run` with ProcessEnv, a 300-second lifetime and `reusable: true`. Approve for the conversation in the UI. The approver can limit the request to one use.
4. Poll `access_status` for the request. Pass the returned consentId as `consent_id` and a new `execution_key` to each `process_run`. Use the same key only for a retry of the identical request. Check `execution_status`. Conversation B must obtain its own approval.
5. Revoke in the dashboard or call `access_release`. Close the session when finished. Closing one session revokes its grants. The dedicated binding can still open a new session and request a new decision.

## Host support

| Host | Origin of identity | Reuse |
|---|---|---|
| Windows isolated MCP processes, tested through the integration harness | Administrator issues a dedicated token per process | Tested across two simultaneous conversations and restart |
| Ubuntu 24.04 under WSL2 | Dedicated token per isolated MCP process | Tested across two simultaneous conversations and restart |
| macOS isolated MCP processes | Same design, native test results pending | CI configured |
| Shared MCP process or ordinary paired token | Caller label only | Single-use grants |
| Codex or Claude with automatic thread IDs | No native host attestation integrated | Use single-use unless a trusted launcher isolates tokens |

The dedicated token authenticates a broker scope. The host must keep it private to the intended conversation. A client sharing that token across chats shares the same permissions. Workspace and conversation labels alone confer no authority. The loopback UI assumes a trusted local user. Keep agents that control the approval browser away from sensitive deployments.

## Registry and rotation

Set `CB_EDIT_REGISTRY=1` on BrokerHost only to enable the administrative JSON editor. This grants power to configure executable commands. Leave it disabled where the browser is not trusted. Use a persistent, writable registry outside the package. The editor validates the complete registry, checks the submitted revision, saves a .previous copy and cancels affected requests and grants. To roll back, review the previous JSON and resubmit it against the current revision. Editing the file externally requires restarting the broker.

Existing resource IDs continue to work. A missing server ID defaults to the first path segment. A missing profile ID defaults to the full resource ID. An empty allowedClients array makes the resource visible to all paired clients. Use exact client IDs to restrict visibility. Keep tokens out of configuration. The declared endpoint and permissions are metadata. Bind a provider credential with the required scope and a trusted executable configured for that target.

Rotate by saving a replacement at the same vault reference. Existing access is invalidated locally. Revoke old tokens separately at the provider. The local/ namespace is reserved for generated credentials scoped to a session. Regenerate legacy temporary references after upgrade.
