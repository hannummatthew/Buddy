# Buddy (Groq fork)

> An agentic AI crewmate that listens, reasons about the run, uses real game tools, remembers the session and slowly gets stranger.

**Buddy** is a voice-first AI crewmate for **Lethal Company v81**. He is not a menu of scripted voice commands. Talk to him naturally and a decision-making model receives fresh host-side game context, decides whether to answer or use one of Buddy's bounded game tools, then reacts to the real result.

He can follow or wait, scout ahead, fetch scrap, return items to the ship, inspect ship and crew state, check moons and the store, buy equipment, and operate supported facility and ship controls. You do not need to memorize exact phrases or command syntax.

## This fork

This repository is a fork of [TESTYEE-09/buddy](https://github.com/TESTYEE-09/buddy), published on Thunderstore by **nomae** as [Buddy](https://thunderstore.io/c/lethal-company/p/nomae/Buddy/). All credit for the original design, the slow-burn character arc, the host-authoritative multiplayer architecture, and the OpenAI Realtime voice pipeline belongs to the upstream project.

The upstream mod runs entirely on **OpenAI's Realtime API**. This fork adds a second, independent decision-and-voice backend on **Groq** — a free/low-cost alternative to running Buddy, built with the following goals:

- Make Buddy usable without an OpenAI Realtime subscription.
- Keep the same crewmate behavior, personality and tool set regardless of which backend answers.
- Shrink the per-call payload enough that Groq's stateless Chat Completions API (which re-sends and re-bills the full system prompt and tool definitions on every single request, unlike OpenAI's persistent session) can sustain a voice command roughly every 6-7 seconds without hitting free-tier rate limits.

Everything described in **"Groq mode"** below is new in this fork. Everything else in this README describes behavior inherited from upstream and still applies when running in the default OpenAI mode.

## Quick start

### Option A — OpenAI Realtime (upstream default)

1. Install **BepInExPack 5.4.2100** and **LethalSettings 1.4.1**. Thunderstore/r2modman installs both automatically.
2. Install Buddy on every player in the lobby with the exact same version.
3. Open **Settings > Mod Settings > Buddy**.
4. Create an OpenAI Platform API key, add API credit, paste the key into Buddy's settings, then press **Save key** and **Test key**.
5. Host a lobby and hold **B** to speak.

Only the host needs an API key. It is stored in Windows Credential Manager and is never sent to clients.

Buddy uses the **OpenAI API**, billed separately from ChatGPT. See the [OpenAI billing page](https://platform.openai.com/settings/organization/billing/overview) and [API key page](https://platform.openai.com/api-keys).

### Option B — Groq (this fork)

1. Install BepInExPack 5.4.2100 and LethalSettings 1.4.1, same as above.
2. Build this fork from source (see **Building from source** below) and drop the resulting `LethalAICrewmate.dll` into `BepInEx/plugins/nomae-Buddy/`, replacing the upstream one.
3. Create a free [Groq API key](https://console.groq.com/keys).
4. Set it as a permanent environment variable (Buddy currently has no settings-menu field for the Groq key, unlike OpenAI's):
   ```powershell
   setx LETHAL_AI_GROQ_API_KEY "gsk_your_key_here"
   ```
   `setx` persists the variable for new processes — close and reopen Steam/the game afterward. A session-only `$env:` set in a terminal will not reach the game.
5. Accept the TTS model's one-time terms at [console.groq.com/playground?model=canopylabs%2Forpheus-v1-english](https://console.groq.com/playground?model=canopylabs%2Forpheus-v1-english) (open the model, accept terms). Without this, speech synthesis returns an error.
6. In `BepInEx/config/com.lethalaicrewmate.buddy.cfg`, under `[AI]`, set:
   ```ini
   GroqVoiceMode = true
   ```
7. Host a lobby and hold **B** to speak, same as the OpenAI path.

Host-only, same as OpenAI mode: only the host needs a Groq key, and audio/results are distributed to clients the same way regardless of which backend decided them.

## Groq mode: what it changes

With `GroqVoiceMode = true`:

- **Speech-to-text**: your push-to-talk recording is transcribed by Groq's `whisper-large-v3-turbo`.
- **Decision-making**: the transcript, live game context and a compact system prompt go to Groq's `openai/gpt-oss-20b` via Chat Completions, which decides whether to just reply or call one of Buddy's game tools (the same tool set as the OpenAI path — move/follow/fetch/scout, ship and facility controls, store purchases, item spawning).
- **Text-to-speech**: the spoken reply is synthesized by Groq's `canopylabs/orpheus-v1-english` (voice `austin`) and played back through the same spatial-audio system the OpenAI path uses.
- **Autonomous speech** (ambient observations and danger callouts) also routes through Groq when this mode is on, instead of requiring an OpenAI key.

With `GroqVoiceMode = false` (default), none of the above applies and Buddy behaves exactly as upstream.

There is also a `GroqTestViaTypedChat` toggle under `[AI]`, off by default — a temporary test hook that lets you address Buddy in typed chat and get a Groq-decided reply back as a chat message, without needing to use voice. It does not affect normal push-to-talk behavior either way.

### Why a second backend, and why so much prompt engineering

Groq's Chat Completions API has no persistent session: every single request (including every extra round of a multi-step tool-calling turn) re-sends and re-bills the full system prompt and tool definitions against a token-per-minute rate limit. The original OpenAI-sized prompt (roughly 4,700 tokens per call) would hit Groq's free-tier limits after just a couple of exchanges. This fork uses a separate, heavily condensed contract and tool-definition set (`BuddyConversationPrompt.BuildGroqContract`/`BuildGroqTurnContext`, `GroqDecisionClient.ToolDefinitionsJson`) that cuts a typical turn to under 900 tokens, while keeping the same identity, tone, scope and safety rules as the full OpenAI contract. The OpenAI path is untouched by any of this — it still uses the original, richer prompt.

### Known limitations (Groq mode)

- Buddy cannot independently enter or explore the facility on his own ("go in alone" is correctly refused rather than attempting something he can't do).
- Ambient small-talk during quiet downtime, separation from the crew, or noticing valuable scrap does not currently trigger autonomous speech (a pre-existing restriction in `BuddyAutonomy`, present regardless of backend) — only hazard warnings and witnessed-death reports do.
- `openai/gpt-oss-20b` is a small, fast model; it occasionally misreads an ambiguous or mistranscribed command, or produces a one-line confirmation without actually having called a tool. Several prompt and tool-description fixes in this fork specifically target the failure patterns observed in testing (see below), but it will not be as reliable as a larger model at the edges.

## Other fixes in this fork

Beyond adding the Groq backend, testing it surfaced and fixed several movement/navigation bugs that exist independently of which AI backend is in use:

- **Items spawned partly embedded in wall geometry** (e.g. the Apparatus) could leave Buddy standing at his closest reachable point forever, just outside normal pickup range, until a stall-recovery safety net eventually teleported him home empty-handed. He now picks up an item he's genuinely arrived next to, even if slightly outside the usual range.
- **A redundant "take it back"-style order while already holding an item** used to restart the fetch search for a *different* loose item with the same name and derail an in-progress delivery. It's now a no-op — he reports he's already carrying it and continues.
- **Returning to the ship from inside the facility** used to attempt a plain walk across what are actually two disconnected NavMeshes (the facility interior and the exterior/ship area are never connected by a walkable path — only an entrance teleport crosses that boundary), silently going nowhere for ~22 seconds before a generic stall-recovery system bailed it out with a teleport. He now crosses that boundary immediately instead of waiting on the stall timer.
- **Resuming following you right after a delivery** had the same disconnected-area problem in reverse (he's at the ship, you're likely still inside), and a dedicated system for handling it was consistently outraced by the slower, generic stall-recovery timer. Fixed the same way: cross immediately on the state transition instead of waiting.

## Talk to him like a crewmate

Hold **B** and speak naturally. Buddy is designed to work from intent and current game state instead of matching fixed command phrases.

Ask him to come with you, stay somewhere, check ahead, bring back scrap, take things to the ship, tell you how the run is going, buy useful gear, or operate a supported door, turret, mine, hangar door or light. The model chooses the appropriate bounded tool when one is needed rather than making you phrase the request a specific way.

Each turn is grounded in live host-side context. The host executes supported actions and returns the real result to the model before Buddy speaks, so he can react to what actually happened instead of blindly announcing success. The model has no file, shell, process, credential or arbitrary-network access.

Typed chat is intentionally ignored by Buddy (outside the `GroqTestViaTypedChat` test hook above). This avoids unnecessary model calls and keeps voice the primary conversational input.

## How the agent works

### OpenAI Realtime path (upstream, default)

```text
push-to-talk voice
        |
        v
gpt-realtime-2.1-mini
  | live game context
  | configurable thinking level
  | bounded game tools
  | native voice output
        |
        v
host game state -> real tool result -> Buddy's spoken reply
```

Thinking level defaults to **low** and is selectable in Buddy's settings (`minimal`, `low`, `medium`, `high`): lower answers faster and costs less, higher judges tool requests better but pauses longer before speaking. Spoken replies target **2-14 words**: concise but not clipped. Responses run to the model's full output ceiling (max_output_tokens `inf`, gpt-realtime-2.1-mini's 32k maximum) shared between reasoning and speech, so a reply is never cut off mid-sentence by a token budget. Ordinary message audio starts as soon as Realtime identifies the output as a message. Tool-call audio remains buffered until the real host-side game result returns, so Buddy cannot announce a false success.

The Realtime session stays connected during play for conversational continuity, supplemented by bounded in-memory context. That lets Buddy remember the current session without turning into permanent chat storage. Typed chat never enters this model path. Context resets with the gameplay/session lifecycle.

### Groq path (this fork, opt-in via `GroqVoiceMode`)

```text
push-to-talk voice
        |
        v
whisper-large-v3-turbo (speech-to-text)
        |
        v
openai/gpt-oss-20b (decision brain, stateless Chat Completions)
  | compact live game context
  | bounded game tools (same tool set as OpenAI path)
        |
        v
host game state -> real tool result -> model's one-line reply
        |
        v
canopylabs/orpheus-v1-english (text-to-speech)
```

Unlike the OpenAI path, there is no persistent session: every round of every turn re-sends the full contract and tool definitions and is billed against Groq's rate limit. Spoken replies target the same **2-14 words**. If the model calls a tool but then returns no text, Buddy still says a short generic acknowledgment rather than staying silent.

## Voice and multiplayer

- Buddy's voice is generated once by the host and synchronized to compatible clients, regardless of which backend decided it.
- Remote push-to-talk audio is sender-bound, version/lobby-gated and rate/size/range limited. Public-lobby access is a separate host opt-in that defaults off.
- Normal Lethal Company voice chat resumes after Buddy push-to-talk releases the microphone.
- Clients never receive the host's API key, for either backend.
- In orbit Buddy is a voice terminal without a body. His body appears outside only after the ship has landed and stopped.

## Story and final stage

The slow-burn arc uses confirmed quota, round and witnessed-death evidence. It saves bounded numeric progress, not dialogue or identities.

Stages are Coworker, OffNote, Unsettling, Cold and Feral. Set `SlowBurnHorror = false` to keep the ordinary coworker.

`FinalStageHostileSpawns` is enabled for new installs. At the final story stage it may release a current-moon creature near a working crewmate, capped at twice per round with a long cooldown. It never targets someone inside the ship, never spawns another Masked and cannot be invoked through chat, voice or model tools. Disable it unless the whole crew agrees.

## Configuration

`BepInEx/config/com.lethalaicrewmate.buddy.cfg`

```ini
[Crewmate]
Name = Buddy
Enabled = true
ChatHearRange = 0          ; 0 = everyone hears Buddy's voice/captions
ChatTriggerRange = 60      ; nearby push-to-talk trigger distance
ObservationIntervalSeconds = 0 ; periodic unsolicited observations off
EnvironmentAwareness = true
SocialAwareness = true

[Character]
SlowBurnHorror = true
ResetSlowBurnProgress = false
DynamicPacing = true
PlayerRelationships = true
FinalStageHostileSpawns = true

[Voice]
Enabled = true
SpokenReplies = true
Volume = 1.25
PushToTalkKey = B
AlternatePushToTalkKey = None
MaxRecordSeconds = 8
InputDevice =
KeepGameVoiceDuringPushToTalk = true
RealtimeVoiceName = ash

[AI]
ReasoningEffort = low      ; minimal | low | medium | high
GroqTestViaTypedChat = false ; this fork: Groq-decided replies to typed chat, for testing
GroqVoiceMode = false        ; this fork: push-to-talk runs entirely on Groq instead of OpenAI Realtime

[Security]
AllowRemoteVoice = true
AllowRemoteVoiceInPublicLobby = false

[Logging]
SaveResponses = false
SavePromptContext = false
```

The native Buddy settings page controls the key, microphone, voice, volume, thinking level, story settings and response saving. The AI panel explicitly identifies the model and the voice-only input path. `GroqVoiceMode` and `GroqTestViaTypedChat` (this fork) do not yet have settings-menu fields — set them directly in the config file, and set the Groq key via the `LETHAL_AI_GROQ_API_KEY` environment variable as described above.

`ObservationIntervalSeconds = 0` is the default. Confirmed danger and important event callouts remain separate from periodic observations, and work on both backends.

## Privacy and cost

- Only the host holds an API key and calls the AI provider — OpenAI by default, or Groq when `GroqVoiceMode` is enabled.
- Typed chat never enters the model or journal (outside the opt-in `GroqTestViaTypedChat` test hook).
- Host and compatible remote push-to-talk audio goes to whichever provider is active — OpenAI Realtime, or Groq's Whisper/Chat Completions/TTS endpoints.
- Generated speech is distributed from the host as bounded PCM audio.
- Buddy has no screen-capture path: the mod cannot read or upload the host's screen.
- The opt-in journal stores Buddy voice-turn results, observations and tool results. It does not save raw voice audio or separately transcribe voice.
- `SavePromptContext` additionally stores the system prompt and live sensor context.

Obtain the crew's consent before enabling response logging.

## Building from source

Targets `netstandard2.1`, pinned to `LethalCompany.GameLibs.Steam 81.0.5-ngd.0`.

```powershell
dotnet restore src/LethalAICrewmate.csproj
dotnet build src/LethalAICrewmate.csproj -c Release
dotnet run --project tests/ReleaseChecks/ReleaseChecks.csproj -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File pack.ps1
```

`pack.ps1` builds the DLL, validates the package and creates the Thunderstore ZIP. Generated DLLs and ZIPs are not committed.

For local iteration without packaging, `dotnet build src/LethalAICrewmate.csproj` and copy `src/bin/Debug/netstandard2.1/LethalAICrewmate.dll` into your `BepInEx/plugins/nomae-Buddy/` folder, replacing the existing one.

Full security model: [SECURITY.md](SECURITY.md). Current handoff: [HANDOFF.md](HANDOFF.md). Design spec: [SPEC.md](SPEC.md).

## Upstream

- Original project: [TESTYEE-09/buddy](https://github.com/TESTYEE-09/buddy)
- Thunderstore package: [nomae/Buddy](https://thunderstore.io/c/lethal-company/p/nomae/Buddy/)
