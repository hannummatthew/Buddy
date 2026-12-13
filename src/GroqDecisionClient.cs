using System;
using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace LethalAICrewmate
{
    /// <summary>
    /// Host-side Groq chat-completions brain: a REST alternative to OpenAiRealtimeVoiceClient for
    /// players running Buddy on a Groq key instead of an OpenAI one. Uses the same contract and
    /// turn-context text (<see cref="BuddyConversationPrompt"/>) and the same tool execution path
    /// (<see cref="BuddyRealtimeTools"/>), so provider choice never changes what Buddy can do or
    /// how he decides to do it -- only which model answers. The tool definitions below duplicate
    /// OpenAiRealtimeVoiceClient's (re-wrapped for Chat Completions' nested function shape rather
    /// than Realtime's flat one) rather than transform that string at runtime, on purpose: keep
    /// them in sync by hand if the Realtime tool set changes, rather than risk a parsing bug
    /// silently sending the model a malformed tool list.
    ///
    /// gpt-oss-20b does not support parallel tool calls, so a turn makes at most one call before
    /// looping back for the model's next decision; MaxToolRounds bounds that loop.
    /// </summary>
    internal static class GroqDecisionClient
    {
        internal static bool HasApiKey => GroqSecrets.HasKey;
        private const int MaxToolRounds = 4;

        // Condensed on purpose (vs. OpenAiRealtimeVoiceClient's own, more heavily-annotated tool set):
        // Groq's Chat Completions API is stateless, so this whole block is re-sent, and re-billed
        // against the token-per-minute rate limit, on every single HTTP call. Parameter schemas are
        // unchanged (needed for correct function calling); only the prose descriptions are trimmed,
        // with the main disambiguation guidance ("only on a direct order right now") moved once into
        // BuddyConversationPrompt.BuildGroqContract instead of being repeated per tool.
        private const string ToolDefinitionsJson =
            "{\"type\":\"function\",\"function\":{\"name\":\"move_buddy\",\"description\":\"Move Buddy on a direct order right now. fetch_scrap = walk over and bring back a real nearby item; use this for pick up/grab/take, never spawn_item.\",\"parameters\":{\"type\":\"object\",\"properties\":{\"action\":{\"type\":\"string\",\"enum\":[\"follow\",\"stay\",\"return_to_ship\",\"fetch_scrap\",\"scout_ahead\"]},\"distance_metres\":{\"type\":\"number\"},\"bring_to_player\":{\"type\":\"boolean\"},\"item_name\":{\"type\":\"string\"}},\"required\":[\"action\"]}}},\n" +
            "{\"type\":\"function\",\"function\":{\"name\":\"get_ship_status\",\"description\":\"Read time, credits, quota, moon, weather, crew or scrap status.\",\"parameters\":{\"type\":\"object\",\"properties\":{\"topic\":{\"type\":\"string\"}}}}},\n" +
            "{\"type\":\"function\",\"function\":{\"name\":\"list_moons\",\"description\":\"List available moons.\",\"parameters\":{\"type\":\"object\",\"properties\":{}}}},\n" +
            "{\"type\":\"function\",\"function\":{\"name\":\"show_store\",\"description\":\"Read the store and credits.\",\"parameters\":{\"type\":\"object\",\"properties\":{}}}},\n" +
            "{\"type\":\"function\",\"function\":{\"name\":\"route_moon\",\"description\":\"Route the ship to a named moon.\",\"parameters\":{\"type\":\"object\",\"properties\":{\"moon\":{\"type\":\"string\"}},\"required\":[\"moon\"]}}},\n" +
            "{\"type\":\"function\",\"function\":{\"name\":\"buy_item\",\"description\":\"Buy a store item on an explicit buy/purchase request. Never for pleading (use spawn_item).\",\"parameters\":{\"type\":\"object\",\"properties\":{\"item\":{\"type\":\"string\"},\"quantity\":{\"type\":\"integer\"}},\"required\":[\"item\"]}}},\n" +
            "{\"type\":\"function\",\"function\":{\"name\":\"control_facility_object\",\"description\":\"Open/close a coded door, turret or landmine. The code is the object\'s number.\",\"parameters\":{\"type\":\"object\",\"properties\":{\"code\":{\"type\":\"string\"},\"kind\":{\"type\":\"string\",\"enum\":[\"door\",\"turret\",\"landmine\"]},\"enabled\":{\"type\":\"boolean\"}},\"required\":[\"kind\",\"enabled\"]}}},\n" +
            "{\"type\":\"function\",\"function\":{\"name\":\"set_hangar_doors\",\"description\":\"Open or close the ship/hangar main door -- this IS what the ship door, launching, and taking off mean.\",\"parameters\":{\"type\":\"object\",\"properties\":{\"open\":{\"type\":\"boolean\"}},\"required\":[\"open\"]}}},\n" +
            "{\"type\":\"function\",\"function\":{\"name\":\"set_ship_lights\",\"description\":\"Turn ship lights on or off.\",\"parameters\":{\"type\":\"object\",\"properties\":{\"on\":{\"type\":\"boolean\"}},\"required\":[\"on\"]}}},\n" +
            "{\"type\":\"function\",\"function\":{\"name\":\"spawn_item\",\"description\":\"Materializes a NEW item from nothing, only for an actual plea with please/begging. Never for pick up/grab/take an existing item -- that is move_buddy fetch_scrap.\",\"parameters\":{\"type\":\"object\",\"properties\":{\"item\":{\"type\":\"string\"},\"quantity\":{\"type\":\"integer\"}},\"required\":[\"item\"]}}}";

        /// <summary>
        /// Runs one full turn: builds the contract + turn context, asks Groq to decide, executes
        /// each tool call it makes (one per model turn) against the live game, then asks again
        /// until the model answers with a spoken line instead of another tool call. Calls
        /// <paramref name="onComplete"/> with the final spoken text, or null if the turn produced
        /// nothing to say (no key configured, a request failed, or the round cap was hit).
        /// </summary>
        internal static IEnumerator DecideAsync(string speaker, int playerId, string spokenText, Action<string> onComplete)
        {
            Plugin.Log?.LogInfo($"GROQ-FLOW DecideAsync START speaker={speaker} playerId={playerId} textLen={spokenText?.Length ?? 0} hasApiKey={HasApiKey}");

            if (!HasApiKey)
            {
                Plugin.Log?.LogWarning("GROQ-FLOW DecideAsync ABORT: no API key visible to GroqSecrets.CurrentKey at this point.");
                onComplete?.Invoke(null);
                yield break;
            }

            string contract = BuddyConversationPrompt.BuildGroqContract();
            string turnContext = BuddyConversationPrompt.BuildGroqTurnContext(speaker, playerId);
            // An observation turn (speaker == null, e.g. autonomous ambient chatter or a danger
            // callout) already has its own framing baked into spokenText ("[Observation] ...") by
            // LlmClient; wrapping it in "Speaker said" too would contradict BuildGroqTurnContext's
            // own "Nobody spoke to you" line for that same turn.
            string userContent = string.IsNullOrWhiteSpace(spokenText)
                ? turnContext
                : turnContext + (string.IsNullOrWhiteSpace(speaker)
                    ? "\n" + spokenText
                    : "\nSpeaker said: \"" + spokenText + "\"");

            var history = new StringBuilder();
            bool anyToolCalled = false;

            for (int round = 0; round < MaxToolRounds; round++)
            {
                string body = BuildRequestBody(contract, userContent, history.ToString());
                Plugin.Log?.LogInfo($"GROQ-FLOW round={round} POSTing to {GroqSecrets.ChatEndpoint} bodyLen={body.Length} model={BuddyAiArchitecture.GroqChatModel}");

                string response = null;
                bool sawCallback = false;
                yield return PostChatCompletion(body, r => { response = r; sawCallback = true; });

                Plugin.Log?.LogInfo($"GROQ-FLOW round={round} callbackInvoked={sawCallback} responseIsNull={response == null} responseLen={response?.Length ?? 0}");

                if (response == null) { onComplete?.Invoke(null); yield break; }

                Plugin.Log?.LogInfo($"GROQ-FLOW round={round} usage: {ExtractUsageSummary(response)}");
                Plugin.Log?.LogInfo($"GROQ-FLOW round={round} responseSnippet={Truncate(response, 400)}");

                if (!TryExtractToolCall(response, out string toolName, out string toolCallId, out string toolArgs))
                {
                    string finalReply = ExtractContent(response);
                    // gpt-oss-20b occasionally returns an empty content string right after a tool
                    // round instead of a one-line confirmation. Silence there reads as "did nothing
                    // happen?" even though the action already went through, so fall back to a short
                    // generic line rather than passing blank through to onComplete.
                    if (string.IsNullOrWhiteSpace(finalReply) && anyToolCalled)
                    {
                        finalReply = "Done.";
                        Plugin.Log?.LogInfo($"GROQ-FLOW round={round} empty content after tool call -> substituting fallback reply.");
                    }
                    Plugin.Log?.LogInfo($"GROQ-FLOW round={round} no tool call -> final reply: {Truncate(finalReply, 200) ?? "(null)"}");
                    onComplete?.Invoke(finalReply);
                    yield break;
                }

                Plugin.Log?.LogInfo($"GROQ-FLOW round={round} tool call extracted: name={toolName} callId={toolCallId} args={Truncate(toolArgs, 200)}");

                anyToolCalled = true;
                string toolResult = BuddyRealtimeTools.Execute(toolName, toolArgs, playerId);
                Plugin.Log?.LogInfo("Groq tool " + toolName + " -> " + toolResult);

                if (history.Length > 0) history.Append(',');
                history.Append("{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"")
                       .Append(toolCallId).Append("\",\"type\":\"function\",\"function\":{\"name\":\"")
                       .Append(toolName).Append("\",\"arguments\":\"").Append(LlmClient.Escape(toolArgs)).Append("\"}}]}");
                history.Append(",{\"role\":\"tool\",\"tool_call_id\":\"").Append(toolCallId)
                       .Append("\",\"content\":\"").Append(LlmClient.Escape(toolResult)).Append("\"}");
            }

            Plugin.Log?.LogWarning("Groq turn hit the tool-round cap (" + MaxToolRounds + ") without a spoken reply.");
            onComplete?.Invoke(null);
        }

        private static string ExtractUsageSummary(string response)
        {
            int at = response.IndexOf("\"usage\":", StringComparison.Ordinal);
            if (at < 0) return "(no usage field)";
            int promptTok = ExtractIntAfter(response, at, "prompt_tokens");
            int completionTok = ExtractIntAfter(response, at, "completion_tokens");
            int totalTok = ExtractIntAfter(response, at, "total_tokens");
            return $"prompt_tokens={promptTok} completion_tokens={completionTok} total_tokens={totalTok}";
        }

        private static int ExtractIntAfter(string json, int fromIndex, string key)
        {
            int keyAt = json.IndexOf("\"" + key + "\"", fromIndex, StringComparison.Ordinal);
            if (keyAt < 0) return -1;
            int colon = json.IndexOf(':', keyAt + key.Length + 2);
            if (colon < 0) return -1;
            int at = colon + 1;
            while (at < json.Length && char.IsWhiteSpace(json[at])) at++;
            int start = at;
            while (at < json.Length && (char.IsDigit(json[at]) || json[at] == '-')) at++;
            return int.TryParse(json.Substring(start, at - start), out int v) ? v : -1;
        }

        private static string Truncate(string s, int max)
        {
            if (s == null) return null;
            return s.Length <= max ? s : s.Substring(0, max) + "...(+" + (s.Length - max) + " more)";
        }

        private static string BuildRequestBody(string contract, string userContent, string history)
        {
            var sb = new StringBuilder(contract.Length + userContent.Length + history.Length + ToolDefinitionsJson.Length + 256);
            sb.Append("{\"model\":\"").Append(BuddyAiArchitecture.GroqChatModel).Append('"');
            sb.Append(",\"reasoning_effort\":\"")
              .Append(BuddyAiArchitecture.SanitizeReasoningEffort(Plugin.ReasoningEffort?.Value)).Append('"');
            sb.Append(",\"tool_choice\":\"auto\",\"tools\":[").Append(ToolDefinitionsJson).Append(']');
            sb.Append(",\"messages\":[{\"role\":\"system\",\"content\":\"").Append(LlmClient.Escape(contract)).Append("\"},");
            sb.Append("{\"role\":\"user\",\"content\":\"").Append(LlmClient.Escape(userContent)).Append('"').Append('}');
            if (history.Length > 0) sb.Append(',').Append(history);
            sb.Append("]}");
            return sb.ToString();
        }

        private static IEnumerator PostChatCompletion(string bodyJson, Action<string> onResult)
        {
            Plugin.Log?.LogInfo($"GROQ-FLOW PostChatCompletion: building UnityWebRequest, bodyBytes={Encoding.UTF8.GetByteCount(bodyJson)}, authHeaderKeyLen={GroqSecrets.CurrentKey?.Length ?? -1}");

            byte[] bodyRaw = Encoding.UTF8.GetBytes(bodyJson);
            using (var uwr = new UnityWebRequest(GroqSecrets.ChatEndpoint, "POST"))
            {
                uwr.uploadHandler = new UploadHandlerRaw(bodyRaw);
                uwr.downloadHandler = new DownloadHandlerBuffer();
                uwr.SetRequestHeader("Content-Type", "application/json");
                uwr.SetRequestHeader("Authorization", "Bearer " + GroqSecrets.CurrentKey);
                uwr.timeout = 20;

                Plugin.Log?.LogInfo("GROQ-FLOW PostChatCompletion: calling SendWebRequest() now...");
                yield return uwr.SendWebRequest();

                Plugin.Log?.LogInfo($"GROQ-FLOW PostChatCompletion: SendWebRequest returned. result={uwr.result} responseCode={uwr.responseCode} error={uwr.error} downloadedBytes={uwr.downloadedBytes}");

                if (uwr.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log?.LogWarning($"Groq chat failed (HTTP {uwr.responseCode}, {uwr.error}): {uwr.downloadHandler?.text}");
                    onResult(null);
                    yield break;
                }
                onResult(uwr.downloadHandler.text);
            }
        }

        private static bool TryExtractToolCall(string response, out string name, out string callId, out string arguments)
        {
            name = callId = arguments = null;
            int at = response.IndexOf("\"tool_calls\":[", StringComparison.Ordinal);
            if (at < 0) return false;
            callId = ExtractStringAfter(response, at, "id");
            name = ExtractStringAfter(response, at, "name");
            arguments = ExtractStringAfter(response, at, "arguments");
            return !string.IsNullOrEmpty(name);
        }

        private static string ExtractContent(string response)
        {
            int at = response.IndexOf("\"content\":", StringComparison.Ordinal);
            if (at < 0) return null;
            return ExtractStringAfter(response, at, "content");
        }

        /// <summary>
        /// Finds the first "key":"value" pair at or after <paramref name="fromIndex"/> and returns
        /// its unescaped value, or null for a missing key or a JSON null/number there instead.
        /// Scoped to a starting position (rather than scanning the whole response) so it safely
        /// picks the tool call's own "id"/"name" out of a larger response that also has a top-level
        /// "id" and other unrelated keys. Same escape handling as BuddyRealtimeTools' JSON helpers.
        /// </summary>
        private static string ExtractStringAfter(string json, int fromIndex, string key)
        {
            int keyAt = json.IndexOf("\"" + key + "\"", fromIndex, StringComparison.Ordinal);
            if (keyAt < 0) return null;
            int colon = json.IndexOf(':', keyAt + key.Length + 2);
            if (colon < 0) return null;
            int at = colon + 1;
            while (at < json.Length && char.IsWhiteSpace(json[at])) at++;
            if (at >= json.Length || json[at] != '"') return null;
            at++;
            var value = new StringBuilder();
            while (at < json.Length)
            {
                char c = json[at++];
                if (c == '"') break;
                if (c != '\\' || at >= json.Length) { value.Append(c); continue; }
                char escaped = json[at++];
                switch (escaped)
                {
                    case 'n': value.Append('\n'); break;
                    case 'r': value.Append('\r'); break;
                    case 't': value.Append('\t'); break;
                    case '"': value.Append('"'); break;
                    case '\\': value.Append('\\'); break;
                    case '/': value.Append('/'); break;
                    default: value.Append(escaped); break;
                }
            }
            return value.ToString();
        }
    }
}
