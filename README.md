# AmongUsLLMBot (BepInEx 6 IL2CPP)

A BepInEx plugin that lets an LLM (via the Claude CLI, Antigravity CLI, or an HTTP API) act as an AI player in Among Us: chatting in meetings, voting, moving, doing tasks, and reporting bodies.

## Use only in private or local games
- Do not use this in public online lobbies. It can break Among Us's rules and may get your account restricted.
- This build has no web dashboard, no remote access, and no automatic lobby joining or hopping.

## Features
- Meeting chat and voting.
- Movement and task completion, body reporting.
- Impostor actions (kill, vent, sabotage) when enabled.
- Per-match lessons: after each match the bot asks the model for one short lesson and keeps the latest ones for later matches. Stored in `BepInEx\config\AmongUsLLMBot_lessons.json`.
- F8 toggles the bot on and off. F9 shows or hides the in-game menu.

## Requirements
- Among Us with BepInEx 6 IL2CPP installed.
- One LLM backend:
  - **Claude CLI:** `claude` installed and signed in. Set `ProviderMode = ClaudeCli` and `ModelName = haiku`.
  - **Antigravity CLI:** `agy` installed and signed in. This is the default `ProviderMode` (`AgyCli`).
  - **Codex CLI:** `codex` installed and signed in (`codex login`). Set `ProviderMode = CodexCli`.
  - **API (HTTP):** an API endpoint and key. Set `ProviderMode = Http`. Works with Anthropic's Messages API and with any OpenAI-compatible chat completions endpoint (OpenAI, Ollama, LM Studio, OpenRouter, and similar).
- The default `ClaudeCliPath`, `AgyCliPath` and `CodexCliPath` are just `claude.exe`, `agy.exe` and `codex.exe`. Put them on your PATH, or set the full path in the config. For Codex, if `codex.exe` isn't found the bot falls back to `codex` on PATH through `cmd`, which covers the npm `codex.cmd` shim.

## Build
Point the build at your Among Us install:

```
dotnet build AmongUsLLMBot.csproj -p:AmongUsDir="C:/Program Files (x86)/Steam/steamapps/common/Among Us"
```

Copy `bin/Debug/net6.0/AmongUsLLMBot.dll` into `BepInEx\plugins`. Launch the game once to generate `BepInEx\config\com.user.amongusllmbot.cfg`.

## Configuration
Edit `BepInEx\config\com.user.amongusllmbot.cfg`:
- `BotEnabled`: whether the bot is on (default off). Toggle in game with F8.
- `ProviderMode`: `AgyCli`, `ClaudeCli`, `CodexCli`, or `Http`.
- `ModelName`: for example `haiku` or `sonnet` (Claude CLI), a model slug (Antigravity CLI), a Codex model such as `gpt-5-codex` (Codex CLI), or any model id the HTTP endpoint serves.
- `CodexCliPath`: path to `codex.exe` when `ProviderMode = CodexCli`.
- `EndpointUrl`: used only with `Http`. Set it to an Anthropic Messages URL or an OpenAI-compatible chat completions URL, for example `https://api.openai.com/v1/chat/completions` or `http://localhost:11434/v1/chat/completions` for Ollama.
- `ApiFormat`: used only with `Http`. `Auto` (default) picks Anthropic format when the URL contains `anthropic.com` and OpenAI format otherwise. Force `Anthropic` or `OpenAI` if your endpoint doesn't match.
- `ApiKey`: used only with `Http`. Leave empty to read `ANTHROPIC_API_KEY` (Anthropic format) or `OPENAI_API_KEY` (OpenAI format) from the environment. Don't commit a real key.
- `AllowChat`, `AllowVote`, `AllowMove`, `AllowReport`, `AllowImpostorActions`: turn individual behaviours on or off.
- `AllowLobbyChat`: chatting in the pre-game lobby (default off).
