# GreatTamanaApp

Avalonia chat/agent desktop app. Target: `net10.0`, win-x64, single-file.

## Setup
1. Copy `GTA.App/Config/init.ini.example` to `init.ini` and fill in the values. `init.ini` is gitignored.
2. Optional: `Config/secret.ini` overrides `init.ini`. Also gitignored.

## Build
    dotnet build GTA.slnx -c Release
    dotnet publish GTA.App -c Release

## Projects
- GTA.App: UI (exe)
- GTA.Core: config, LLM clients, credentials
- GTA.Builder: agentic loop
- GTA.Tools / GTA.Tools.Impl: tool descriptors / implementations
- GTA.PptxLib, GTA.DocxLib: document extractors

## HTTP API + command line (not in the co-worker build)
The app starts a local HTTP + JSON API. Use it to create chats, send messages to ANY chat, read history,
create tasks and preload tools. Source: `GTA.App/Src/HttpServer/HttpApiServer.cs` (HTTP) and
`GTA.App/Src/ChatWindow/LlmChatWindow.RemoteApi.cs` (what runs on the UI thread).

- Listens on `127.0.0.1`, first free port from `9877` (`GTA_HTTP_PORT` or `--http-port N` changes the start). Off: `--no-http` or `GTA_HTTP=0`.
- Every call except `GET /health` needs `Authorization: Bearer <token>`. Port + token are in `%LOCALAPPDATA%\GTA\api\<pid>.json`.
  Anyone who can read that file can make the agent run its tools. Treat it like a password.
- Calls that carry an `Origin` header (= from a browser page) are refused.
- A remote call never changes the visible chat, unless you send `"activate": true`.

| Call | Meaning |
|---|---|
| `GET /info` | backends, agents, chat count |
| `GET /tools?q=` | tools (`preloadable:false` = only a human can enable it in the UI) |
| `GET /chats[?all=true]` | list chats (`all` = also task steps and sub agents) |
| `POST /chats` `{title?, tools?[], activate?, message?, files?[], agent?, backend?, wait?, timeoutSeconds?}` | new chat; with `message` it also sends the first message |
| `GET /chats/{id}` | one chat. A Task also shows its steps and their `chatId` |
| `POST /chats/{id}/messages` `{text, files?[], agent?, backend?, tools?[], wait?, timeoutSeconds?}` | send a message. `wait:true` returns the answer. 409 if the chat is busy |
| `GET /chats/{id}/history?last=N&tools=true&thinking=true&maxToolChars=2000` | history |
| `GET /chats/{id}/wait?timeout=600` | wait until the chat is not running |
| `POST /chats/{id}/stop` | stop the turn / cancel the task |
| `GET /chats/{id}/tools`, `POST /chats/{id}/tools` `{set?[], add?[], remove?[]}` | preload tools (applies from the NEXT message) |
| `POST /tasks` `{units[], title?, backend?, scheduledAt?, activate?}` | new task. Unit: `{kind:"prompt", prompt, files?, tools?, effort?}` or `{kind:"wait", waitSeconds}` |
| `GET /tasks/{id}` | task status + steps |

`{id}` is the full id, a unique prefix (6+ chars), or `current`. A step of a task is a normal chat: use its `chatId` for history.

Command line client (PowerShell 5.1 / 7): `tools\gta-cli.ps1`

    .\tools\gta-cli.ps1 chats
    .\tools\gta-cli.ps1 ask  -Text "Summarize README.md" -Tools read_file
    .\tools\gta-cli.ps1 new  -Title "Review"
    .\tools\gta-cli.ps1 send -Chat 3f9a1c -Text "next question" -Wait
    .\tools\gta-cli.ps1 history -Chat 3f9a1c -Last 4 -ToolCalls
    .\tools\gta-cli.ps1 preload -Chat 3f9a1c -Add git_status,git_diff
    .\tools\gta-cli.ps1 task -Prompts "step one","step two" -Title "My task"

Plain curl (replace PORT and TOKEN from the discovery file):

    curl -s -H "Authorization: Bearer TOKEN" http://127.0.0.1:PORT/chats
    curl -s -H "Authorization: Bearer TOKEN" -H "Content-Type: application/json" -d "{\"text\":\"hi\",\"wait\":true}" http://127.0.0.1:PORT/chats/current/messages

Limits (on purpose): a busy chat answers 409 (no queue / injection yet); only `prompt` and `wait` task steps can be created;
tools that only a human may enable (`teams_post_message`, `box_delete_*` ...) are refused (403); an agent / backend
given in a call applies to that one message only (chats do not store them).
