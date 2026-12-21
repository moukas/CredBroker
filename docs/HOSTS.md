# Připojení agentů k CredBrokeru

## Párování

1. Aktualizujte broker, CLI, tray a MCP společně. V nabídce u hodin vyberte **Spárovat klienta nebo konverzaci**. Zadejte vlastní ID klienta pro každou aplikaci, například `vscode-local`. Ve výběru **Důvěryhodný zdroj ID konverzace** vyberte aplikaci a vydejte token. Na Linuxu nebo macOS použijte administrátorské CLI, například `CredentialBroker.Cli client pair vscode-local --host vscode`.
2. Párovací token je tajný. Uložte samotnou hodnotu do soukromého souboru mimo projekt s přístupem jen pro účet spouštějící MCP (na Unixu režim 600, ve Windows odpovídající ACL). Do argumentů ani konverzace token nevkládejte. Pro citlivé nasazení oddělte účet agenta a správce.
3. Procesu MCP nastavte `CB_CLIENT_ID` a absolutní cestu `CB_CLIENT_TOKEN_FILE`. Pokud používáte správce tajemství, můžete místo souboru předat `CB_CLIENT_TOKEN` pouze procesu MCP. Nepředávejte `CB_ADMIN_TOKEN`. Při vlastní konfiguraci musí odpovídat i `CB_HOME` a nastavení IPC. Příklady cest a ID níže nahraďte vlastními.
4. Spusťte MCP s odpovídajícím `--host`. Vyzkoušejte `broker_help` a `session_open` s argumenty `{"project":"demo"}`. Před opakovaným souhlasem ověřte `verifiedConversation: true`, cílový profil a konverzaci ve frontě. Testujte nejdřív s neprodukčními údaji.

| Aplikace | Hodnota pro `--host` | Identita |
|---|---|---|
| Codex | `codex` | `_meta.threadId`, jeden proces na vlákno. Funguje i původní `--codex-threads`. |
| VS Code | `vscode` | `_meta["vscode.conversationId"]` |
| Claude Code | `claude` | `PreToolUse` a `_meta["claudecode/toolUseId"]` |
| OpenCode | `opencode` | Plugin použije `context.sessionID` |
| GitHub Copilot SDK | `copilot` | Hook použije `input.sessionId` |
| Vlastní host | `custom` | Host nastaví `params._meta["credbroker/sessionId"]` mimo argumenty modelu |

Důvěřujte pouze hostiteli, který ovládáte. Identitu pro každý požadavek musí dodat aplikace nezávisle na modelu. Přístup k párovacímu tokenu, hookům nebo procesu MCP je součástí hranice důvěry. Dvě okna se stejnou identitou ve stejném procesu sdílejí oprávnění. Pro nové vlákno musí host přidělit nové ID. Konverzace s novým ID si vyžádá vlastní schválení. Připojení po restartu MCP nebo brokeru ani po uplynutí 24 hodin nepřebírá starý souhlas. Po restartu brokeru restartujte také MCP. Po zrušení párování vydejte nový token.

## VS Code

Do uživatelského [mcp.json](https://code.visualstudio.com/docs/agents/reference/mcp-configuration) přidejte server spravovaný editorem.

```json
{
  "servers": {
    "credbroker": {
      "type": "stdio",
      "command": "C:/Tools/CredBroker/Mcp/CredentialBroker.Mcp.exe",
      "args": ["--host", "vscode"],
      "env": {
        "CB_CLIENT_ID": "vscode-local",
        "CB_CLIENT_TOKEN_FILE": "C:/Private/vscode.token"
      }
    }
  }
}
```

[Implementace VS Code](https://github.com/microsoft/vscode/blob/main/src/vs/workbench/contrib/mcp/common/mcpServer.ts) přidává ID, když má kontext chatu. Volání z jiného runtime nebo bez kontextu ho nemusí obsahovat. Dlouhé identifikátory a URI se ve správě zobrazí jako otisk. Nepoužívejte ID jednotlivého požadavku.

## Claude Code

Vytvořte párování `claude-local` pro `--host claude`. Server pojmenujte přesně `credbroker`. V uživatelské konfiguraci [MCP](https://code.claude.com/docs/en/mcp) použijte tuto položku.

```json
{
  "mcpServers": {
    "credbroker": {
      "command": "C:/Tools/CredBroker/Mcp/CredentialBroker.Mcp.exe",
      "args": ["--host", "claude"],
      "env": {
        "CB_CLIENT_ID": "claude-local",
        "CB_CLIENT_TOKEN_FILE": "C:/Private/claude.token"
      }
    }
  }
}
```

Do uživatelského `~/.claude/settings.json` přidejte [hook PreToolUse](https://code.claude.com/docs/en/hooks). Hook i server musí používat stejnou identitu klienta a instanci brokeru. Argumenty hooku jsou ID klienta a absolutní cesta k souboru s tokenem. Příklad používá cesty bez mezer.

```json
{
  "hooks": {
    "PreToolUse": [{
      "matcher": "^mcp__credbroker__",
      "hooks": [{
        "type": "command",
        "command": "C:/Tools/CredBroker/Mcp/CredentialBroker.Mcp.exe --claude-hook claude-local C:/Private/claude.token"
      }]
    }]
  }
}
```

Na Unixu použijte například `/absolute/Mcp/CredentialBroker.Mcp --claude-hook claude-local /absolute/private/claude.token`. Hook čte JSON ze standardního vstupu. Broker si na dvě minuty uloží jen identitu, název nástroje a jednorázové ID volání. Zadané argumenty hook do brokeru neposílá. Vstup s `agent_id` dostane vlastní oddělený kontext.

[CLAUDE_CODE_SESSION_ID](https://code.claude.com/docs/en/env-vars) v běžícím procesu MCP po `/clear` zůstává původní. Proto ho nepoužíváme. Pole [claudecode/toolUseId](https://github.com/anthropics/claude-code/issues/41836) závisí na verzi klienta. Pokud chybí nebo hook neproběhne, přístup se zamítne. Pro Claude Desktop bez tohoto hooku použijte běžné párování.

## OpenCode

Připravte soubor `~/.config/credbroker/opencode.json` v domovském adresáři uživatele i na Windows.

```json
{
  "executable": "C:/Tools/CredBroker/Mcp/CredentialBroker.Mcp.exe",
  "clientId": "opencode-local",
  "tokenFile": "C:/Private/opencode.token"
}
```

Volitelné položky jsou `home`, `pipeInstance` a `runtimeDir`. Používejte důvěryhodné absolutní cesty. Vyberte jednu verzi pluginu.

- [OpenCode V2](https://opencode.ai/docs/build/plugins/) používá `@opencode/plugin`. Do adresáře pluginu `.opencode/plugins/credbroker/` v důvěryhodném projektu zkopírujte pouze `adapters/opencode/index.ts` a `bridge.mjs`. Plugin načte seznam nástrojů a jejich schémata ze serveru. Začněte nástrojem `credbroker_broker_help`.
- Pro OpenCode V1 s `@opencode-ai/plugin` použijte `legacy.ts` jako soubor `credbroker.ts` v adresáři pluginů. Umístěte `bridge.mjs` vedle něj. Nástroji `credbroker` předejte `name` a `arguments_json`, např. `broker_help` a `{}`.

Plugin spouští vlastní MCP. Druhý server přes standardní konfiguraci OpenCode nepřidávejte. [Kontext nástroje](https://opencode.ai/docs/build/plugins/server/) je zdrojem ID pro každý požadavek.

## GitHub Copilot SDK a vlastní integrace

V aplikaci používající [Copilot SDK](https://github.com/microsoft/copilot-sdk/blob/main/docs/hooks/pre-mcp-tool-call.md) nakonfigurujte stdio server `credbroker` s argumenty `["--host","copilot"]`. Importujte `onPreMcpToolCall` z `adapters/copilot.mjs` a zaregistrujte jej ve volbě `hooks.handlers.onPreMcpToolCall` při vytváření relace. Překontrolujte podporu `sessionId` v použité verzi SDK.

Pro vlastní adaptér zvolte `--host custom` a vždy přepište `params._meta["credbroker/sessionId"]` stabilním neprázdným identifikátorem skutečného chatu. Nikdy jej nekopírujte z argumentů nástroje. Jinak použijte samostatné běžné párování bez `--host` s jednorázovým schvalováním. Běžný sdílený klient neposkytuje izolaci chatů.

## Kontrola

`tests/e2e.ps1` testuje skutečné procesy MCP, broker, hook Claude a předání testovací hodnoty s napodobenými vstupy hostitelů. `node tests/host-adapters.mjs` po sestavení Release ověřuje adaptér OpenCode se skutečným MCP a funkci pro Copilot SDK. `py -3 tests/codex-threads.py` používá skutečný Codex CLI ve Windows. Před nasazením v konkrétní aplikaci ověřte dvě současné konverzace, kontrolu cizího souhlasu a zrušení jednoho přístupu bez ovlivnění druhého.
