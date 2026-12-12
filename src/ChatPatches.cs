using System;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace LethalAICrewmate
{
    [HarmonyPatch(typeof(HUDManager), nameof(HUDManager.AddTextToChatOnServer))]
    internal static class Patch_AddTextToChatOnServer
    {
        [HarmonyPostfix]
        private static void Postfix(string chatMessage, int playerId)
        {
            try
            {
                ChatObserver.OnServerChat(chatMessage, playerId);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"AddTextToChatOnServer patch: {ex}");
            }
        }
    }

    [HarmonyPatch(typeof(HUDManager), nameof(HUDManager.AddPlayerChatMessageServerRpc))]
    internal static class Patch_AddPlayerChatMessageServerRpc
    {
        [HarmonyPostfix]
        private static void Postfix(string chatMessage, int playerId)
        {
            try
            {
                // Host receives ServerRpc; observe here as a belt-and-suspenders path.
                if (CrewmateSpawner.IsHost())
                    ChatObserver.OnServerChat(chatMessage, playerId);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"AddPlayerChatMessageServerRpc patch: {ex}");
            }
        }
    }

    public static class ChatObserver
    {
        private static int _lastGroqPlayerId = -1;
        private static string _lastGroqMessage;
        private static float _lastGroqTime = -999f;

        public static void OnServerChat(string chatMessage, int playerId)
        {
            try
            {
                if (!CrewmateSpawner.IsHost()) return;
                if (string.IsNullOrWhiteSpace(chatMessage)) return;
                if (Plugin.Enabled != null && !Plugin.Enabled.Value) return;
                if (!CrewmateSpawner.CanTalkToBuddy) return;

                // Buddy is voice-only for conversational input. Keep observing ordinary chat
                // for turn-taking/social bookkeeping, but never send typed chat to the model.
                string msg = chatMessage.Trim();
                string lower = msg.ToLowerInvariant();
                if (lower.Contains("joined the") || lower.Contains("left the") ||
                    lower.Contains("was kicked") || playerId < 0)
                    return;

                LlmClient.NotePlayerInteraction();
                Plugin.Log?.LogDebug($"Chat observed without Buddy response (playerId={playerId}, chars={msg.Length}).");

                string speakerName = GetPlayerName(playerId);
                bool addressed = lower.Contains((Plugin.CrewmateName?.Value ?? "Buddy").ToLowerInvariant()) ||
                                 lower.Contains("buddy");
                BuddySocialIntelligence.NoteSpeech(playerId, speakerName, addressed);
                if (addressed) BuddyRelationships.NoteAddressing(speakerName);

                // TEMPORARY: see Plugin.GroqTestViaTypedChat. Only fires when explicitly addressed,
                // so it never duplicates the ordinary bookkeeping above for passing chat.
                // Hosted on Plugin.Host (not Plugin.Instance) to match every other coroutine in this
                // codebase (CrewmateSpawner, BuddySettingsMenu) -- Plugin.Instance's own GameObject does
                // not reliably survive past the first few seconds after startup.
                if (addressed && Plugin.GroqTestViaTypedChat?.Value == true)
                {
                    // Two Harmony patches call OnServerChat for the same message on purpose
                    // (belt-and-suspenders chat bookkeeping -- see the patch classes below), so this
                    // block alone would fire the Groq request two or three times per typed message.
                    // Skip repeats of the same (playerId, text) seen in the last second so exactly
                    // one Groq call goes out per actual message, without touching the bookkeeping above.
                    bool isDuplicate = playerId == _lastGroqPlayerId &&
                                       string.Equals(msg, _lastGroqMessage, StringComparison.Ordinal) &&
                                       (Time.unscaledTime - _lastGroqTime) < 1f;

                    if (isDuplicate)
                    {
                        Plugin.Log?.LogInfo("GROQ-FLOW gate: skipped duplicate (same playerId+message within 1s).");
                        return;
                    }
                    _lastGroqPlayerId = playerId;
                    _lastGroqMessage = msg;
                    _lastGroqTime = Time.unscaledTime;

                    bool hasKey = GroqSecrets.HasKey;
                    var host = Plugin.Host;
                    bool hostNullUnity = host == null;
                    bool hostNullRaw = object.ReferenceEquals(host, null);
                    Plugin.Log?.LogInfo($"GROQ-FLOW gate: addressed=True flag=True hasKey={hasKey} keyLen={GroqSecrets.CurrentKey?.Length ?? -1} hostNullUnity={hostNullUnity} hostNullRaw={hostNullRaw}");

                    if (hasKey && !hostNullUnity)
                    {
                        Plugin.Log?.LogInfo("GROQ-FLOW gate: starting DecideAsync coroutine on Plugin.Host.");
                        host.StartCoroutine(GroqDecisionClient.DecideAsync(speakerName, playerId, msg, reply =>
                        {
                            Plugin.Log?.LogInfo($"GROQ-FLOW onComplete: reply={(string.IsNullOrWhiteSpace(reply) ? "(null/empty)" : reply)}");
                            if (string.IsNullOrWhiteSpace(reply)) return;
                            try
                            {
                                HUDManager.Instance.AddChatMessage(reply, Plugin.CrewmateName?.Value ?? "Buddy");
                                Plugin.Log?.LogInfo("GROQ-FLOW onComplete: AddChatMessage succeeded.");
                            }
                            catch (Exception ex) { Plugin.Log?.LogWarning($"Groq test reply display: {ex.Message}"); }
                        }));
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"Voice-only chat observer: {ex}");
            }
        }

        private static PlayerControllerB GetPlayerById(int playerId)
        {
            try
            {
                var scripts = StartOfRound.Instance?.allPlayerScripts;
                if (scripts == null) return null;
                foreach (var player in scripts)
                    if (player != null && (int)player.playerClientId == playerId)
                        return player;
                if (playerId >= 0 && playerId < scripts.Length) return scripts[playerId];
            }
            catch { /* ignore */ }
            return null;
        }

        private static string GetPlayerName(int playerId)
        {
            var p = GetPlayerById(playerId);
            if (p != null && !string.IsNullOrEmpty(p.playerUsername))
                return p.playerUsername;
            return $"Player{playerId}";
        }
    }
}
