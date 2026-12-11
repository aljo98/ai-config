# AI Config

Windows (WPF, .NET 9) vmesnik za MCP strežnike, SQL Anywhere baze, skille, agente in nastavitve (Claude Code, ChatGPT/Codex, VS Code, Antigravity, Grok CLI).

## Namestitev (1.1.0)
- Razpakiraj `AiConfig-<verzija>-win-x64.zip` kamorkoli in zaženi `AiConfig.exe` – en sam .exe z vgrajenim .NET 9, namestitev ni potrebna, admin pravice niso potrebne.
- Preverjanje datoteke: `SHA256SUMS.txt` (`Get-FileHash AiConfig.exe`).
- Za ODBC test baz mora biti nameščen 64-bitni gonilnik **SQL Anywhere 17**; za test stdio MCP strežnikov `node` v PATH (kot jih zaganjajo Claude/VS Code).
- Lastni podatki aplikacije: `%LOCALAPPDATA%\AiConfig` (`settings.json` – zadnja mapa in potrjene projektne datoteke; `backups\` – varnostne kopije, lahko vsebujejo skrivnosti). Skrivnosti, premaknjene iz deljenih datotek: Windows Credential Manager → `AiConfig/<IME>`.
- Ob prvem zagonu izven repozitorija izberi projektno mapo (npr. `C:\work\my-repo`) v zavihku MCP – aplikacija si jo zapomni.

### Nova izdaja
```bash
powershell -ExecutionPolicy Bypass -File publish.ps1
```
Zažene teste (Release), nato `dotnet publish` (win-x64, self-contained, single-file, stisnjen) v `publish/` in naredi zip + SHA256. Verzija je `<Version>` v `src/AiConfig.App/AiConfig.App.csproj`. Mapa `publish/` je v `.gitignore`.

## Faza 6 – Nastavitve in hooki (Claude Code, Antigravity)
- Datoteke: uporabnik `~/.claude/settings.json`, projekt `<mapa>/.claude/settings.json` (repo), lokalno `<mapa>/.claude/settings.local.json`, upravljano `%ProgramFiles%\ClaudeCode\managed-settings.json` (samo branje).
- Antigravity: hooki iz `~/.gemini/config/hooks.json` (uporabnik) in `<mapa>/.agents/hooks.json` (repo) so v seznamu hookov kot `dogodek · ime hooka`; **Uredi JSON…** jih preverja po shemi Antigravity (ime → dogodek → `hooks[]`; dogodki SessionStart, PreToolUse, PostToolUse, PreInvocation, PostInvocation, Stop). Dovoljenja in env obstajajo samo za Claude Code.
- Efektivni pogled s prednostjo upravljano > lokalno > projekt > uporabnik: **Dovoljenja** (združena, prikaz deny > ask > allow, z virom), **Hooki** (seštejejo se; ⚠ repo = hook iz deljene datoteke), **Okolje** (višja raven prepiše; občutljive vrednosti zakrite), **Ostalo** (skalarji prepišejo; objekte, npr. `enabledPlugins`, lahko Claude Code združi).
- **Uredi JSON…** s sprotnim preverjanjem (tipi, oblika pravil, znani dogodki hookov), **Dodaj pravilo…** / **Odstrani izbrano** (spremeni samo `permissions`), vse s predogledom in varnostno kopijo.

## Odkrivanje konfiguracij
- Claude Desktop: najprej `%LOCALAPPDATA%\Claude-Data\<paket>\claude_desktop_config.json` (novejše različice), nato MSIX `LocalCache` in `%APPDATA%\Claude`.
- ChatGPT / Codex: `~/.codex/config.toml` (`[mcp_servers.*]`) – v zavihku MCP branje, test in kopiranje v druge cilje; v zavihku SQL urejanje `env` tabele (vse ostalo v TOML ostane).
- Grok CLI (xAI): `~/.grok/config.toml` ali `$GROK_HOME/config.toml` (`[mcp_servers.*]`) – branje, test, kopiranje v druge cilje in urejanje `env` tabele v zavihku SQL (kot Codex; zapis celotnih vnosov v TOML ni podprt). Prikazan je, če mapa obstaja.
- Antigravity: `~/.gemini/config/mcp_config.json` (ali starejši `~/.gemini/antigravity/mcp_config.json`); MiniMax Agent: `~/.minimax/mcp.json` (nov vnos dobi `type`/`enabled`). Prikazana sta, če je aplikacija nameščena.
- Zavihek SQL → **Dodaj instanco v…**: izbrani sql-anywhere vnos (ukaz + baze) se kopira v drug cilj (npr. Claude Code, Antigravity, MiniMax); v deljenih datotekah gesla v Credential Manager.
- VS Code uporabniško: `%APPDATA%\Code\User\mcp.json`. Claude Code: tudi strežniki drugih projektov iz `~/.claude.json`.
- Brez shranjene projektne mape aplikacija uporabi repozitorij, v katerem teče (mapa z `.vscode/mcp.json`). Menjava mape v zavihku MCP osveži vse zavihke.

## Faza 5 – Skilli in agenti
- Mape skillov: Claude Code globalno (`~/.claude/skills/<ime>/SKILL.md`), lokalno (`<mapa>/.claude/skills`) in knjižnice v repozitoriju (`skills/`, `ai-system/skills/` – samo vir). Agenti: `~/.claude/agents/*.md` in `<mapa>/.claude/agents/*.md`. **Antigravity**: skilli `~/.gemini/config/skills` (starejše `~/.gemini/antigravity/skills`) in `<mapa>/.agents/skills`, agenti `~/.gemini/config/agents` in `<mapa>/.agents/agents`. **Grok CLI**: `~/.grok/{skills,agents}` (ali `$GROK_HOME`) in `<mapa>/.grok/{skills,agents}`. Mape orodja, ki ga na računalniku ni, se ne prikažejo. `~/.claude/skills/synced` (upravlja Claude) se preskoči.
- Seznam z oznakami: 🔗 povezava, ⚠ napake frontmatterja, ≠ isto ime z drugačno vsebino drugje, = enaka kopija.
- Preverjanje: `name` (male črke, številke, `-`, do 64, enako imenu mape/datoteke), `description` (obvezno, do 1024), agent `model` (Claude: inherit/sonnet/opus/haiku/fable ali `claude-…`; Antigravity: inherit/flash/pro; Grok: brez preverjanja). Pri Antigravity in Grok je `name` neobvezen (ime = mapa/datoteka).
- **Nov / Uredi** (sprotno preverjanje), **Namesti / kopiraj v** (kopija z dodatnimi datotekami ali **povezava** – directory junction, brez admin pravic), **Odstrani** (mapa → .zip v varnostnih kopijah, povezava se samo odstrani; izvirnik ostane). Pri kopiji .md brez frontmatterja se doda `name` + `description`.

## Faza 3 – SQL Anywhere baze
- Viri: `env` blok vsakega MCP vnosa, ki zaganja `mcp-sqlanywhere*` (Claude Desktop, Claude Code, VS Code). Vsak vir je ločena instanca – sprememba velja samo zanj.
- Urejanje `REMOTE_DATABASES` / `REMOTE_DB_<ALIAS>_*` (alias, port, geslo brez `; { } '`, največ 20 baz). Brez nepotrebnih zapisov privzetih vrednosti; `LOCAL_*` in stari `REMOTE_DB_*` ključi ostanejo.
- Gesla: prazno polje = ohrani. V deljenih datotekah (`.vscode/mcp.json`, `.mcp.json`) geslo ne gre v datoteko – ostane/nastane sklic `${…}`, vrednost gre v Credential Manager + uporabniško spremenljivko.
- **Testiraj povezavo** (ODBC): isti connection string kot `mcp-sqlanywhere` (`ENG` + `CommLinks=TCPIP{…}` ali `ServerName`), `SELECT @@version, DB_NAME(), CURRENT USER`, opozorilo če READ_ONLY, uporabnik pa DBA. Za vire iz repozitorija potrditev, preden se geslo pošlje na strežnik iz datoteke.
- Projektna mapa se izbere v zavihku MCP; po menjavi klikni **Osveži** v zavihku SQL.

## Faza 2 – zapisovanje
- **Nov / Uredi / Kopiraj v / Odstrani**: vsaka sprememba gre skozi predogled (zakrit diff sekcije + opozorila) → varnostna kopija → atomaren zapis. Spremeni se samo sekcija strežnikov (`mcpServers` / `servers` / `projects[mapa].mcpServers`), ostalo ostane bajtno enako.
- Če se datoteka med predogledom in zapisom spremeni (Claude Code piše `~/.claude.json`), se spremembe ponovno uveljavijo na sveži vsebini.
- Kopiranje pretvori sklice: VS Code `${env:X}` ↔ Claude Code `${X}`; opozori na `${workspaceFolder}`, `${input:*}` in cilje brez razreševanja (Claude Desktop).
- **Premakni skrivnosti** (samo `.mcp.json` / `.vscode/mcp.json`): vrednost → Windows Credential Manager (`AiConfig/<IME>`) + uporabniška spremenljivka (HKCU); v datoteki ostane sklic.
- **Varnostne kopije**: `%LOCALAPPDATA%\AiConfig\backups`, 30 na datoteko, obnova je povratna.
- **Test HTTP/SSE**: Streamable HTTP (JSON ali SSE odgovor, `Mcp-Session-Id`), starejši HTTP+SSE, samodejni preklop ob 404/405, 401/403 → »🔒 prijava«.
- Omejitev: komentarji v JSONC (VS Code) se ob zapisu izgubijo – predogled to opozori, izvirnik ostane v kopiji.

## Faza 1 – branje
- Cilji: Claude Desktop (`%APPDATA%` ali MSIX `LocalCache`), Claude Code globalno (`~/.claude.json`), Claude Code lokalno (`~/.claude.json` → `projects[mapa]`), `.mcp.json`, `.vscode/mcp.json`.
- Zavihek **MCP strežniki**: enoten seznam po imenu, kje je definiran, ⚠ če se definicija med cilji razlikuje, zakrite skrivnosti.
- **Testiraj povezavo** (stdio): `initialize` → `tools/list` (vse strani) → ustavitev drevesa procesov. Razreši `${env:X}`, `${X}`, `${X:-privzeto}`, `${workspaceFolder}`, `${userHome}`; `${input:*}` javi kot nerazrešeno.
- Nič se ne zapisuje v konfiguracije (zapis = faza 2). Lastne nastavitve: `%LOCALAPPDATA%\AiConfig\settings.json`.

## Ukazi
```bash
dotnet build AiConfig.sln
```
```bash
dotnet test tests/AiConfig.Tests
```
```bash
dotnet run --project src/AiConfig.App
```

Testi stdio uporabljajo `Fixtures/fake-mcp.js` (potreben `node` v PATH, sicer se preskočijo); HTTP testi lažni strežnik na Kestrelu. Test `WindowsCredentialStore_roundtrip` ustvari in pobriše začasen vnos v Credential Managerju.
