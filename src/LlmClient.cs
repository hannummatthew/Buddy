using System;
using System.Collections;
using System.Text;
using UnityEngine;

namespace LethalAICrewmate
{
    /// <summary>
    /// Small game-facing adapter for Buddy's speech backends. Historically OpenAI Realtime only;
    /// now also routes through GroqDecisionClient/GroqSpeechClient when Plugin.GroqVoiceMode is on,
    /// so autonomous observations (ambient chatter, danger callouts) speak through whichever
    /// backend the player actually has configured, not just OpenAI.
    /// </summary>
    public static class LlmClient
    {

        internal static float LastPlayerInteractionAt { get; private set; } = -999f;
        internal static float LastBuddyLineAt { get; private set; } = -999f;
        public static bool HasApiKey => OpenAiSecrets.HasKey;

        /// <summary>
        /// Whether Buddy currently has ANY backend capable of producing an unprompted line --
        /// OpenAI Realtime, or Groq when GroqVoiceMode is on. BuddyAutonomy gates its whole
        /// ambient-chatter pipeline on this before even building a candidate event, so it must
        /// cover both providers or Groq-only setups silently never speak on their own.
        /// </summary>
        internal static bool CanSpeakAutonomously =>
            OpenAiSecrets.HasKey || (Plugin.GroqVoiceMode?.Value == true && GroqSecrets.HasKey);

        public static void ResetSession()
        {
            LastPlayerInteractionAt = -999f;
            LastBuddyLineAt = -999f;
            OpenAiRealtimeVoiceClient.ResetSession();
        }

        internal static void CancelPendingRequests()
        {
            OpenAiRealtimeVoiceClient.ResetSession();
        }



        public static void EnqueueObservation(string summary) => TryEnqueueObservation(summary);

        internal static bool TryEnqueueObservation(string summary)
        {
            if (string.IsNullOrWhiteSpace(summary)) return false;

            if (Plugin.GroqVoiceMode?.Value == true)
                return TryEnqueueObservationGroq(summary);

            if (!HasApiKey) return false;
            long journalId = ResponseJournal.NoteInput("observation", "game", summary);
            // Live sensors now arrive with every turn's context item; repeating them here would
            // send the same block twice and pay for it twice.
            string content = BuddyFourthWall.MaybeAnnotate("[Observation] " + summary, true);
            bool queued = OpenAiRealtimeVoiceClient.EnqueueText(content, "Game observation", -1, journalId,
                allowTools: false);
            if (!queued) ResponseJournal.Discard(journalId);
            return queued;
        }

        /// <summary>
        /// Groq-backed counterpart to the OpenAI EnqueueText path above: GroqDecisionClient is
        /// stateless REST (no persistent session to enqueue into), so this kicks off a one-shot
        /// coroutine that decides, speaks, and synthesizes exactly like a voice-command turn
        /// (see VoiceCommand.RunGroqVoiceTurn), except the "speaker" is nobody -- an observation.
        /// </summary>
        private static bool TryEnqueueObservationGroq(string summary)
        {
            if (!GroqDecisionClient.HasApiKey) return false;
            var host = Plugin.Host;
            if (host == null) return false;
            string content = BuddyFourthWall.MaybeAnnotate("[Observation] " + summary, true);
            host.StartCoroutine(RunGroqObservationTurn(content));
            return true;
        }

        private static IEnumerator RunGroqObservationTurn(string observationText)
        {
            string reply = null;
            yield return GroqDecisionClient.DecideAsync(null, -1, observationText, r => reply = r);

            if (string.IsNullOrWhiteSpace(reply))
            {
                Plugin.Log?.LogInfo("GROQ-FLOW observation: no spoken reply produced for this turn.");
                yield break;
            }

            try { HUDManager.Instance.AddChatMessage(reply, Plugin.CrewmateName?.Value ?? "Buddy"); }
            catch (Exception ex) { Plugin.Log?.LogWarning($"GROQ-FLOW observation caption display: {ex.Message}"); }

            NoteBuddyLine();
            BuddyConversationMemory.Remember("Game observation", observationText, reply);

            byte[] pcm = null;
            int outSampleRate = 0;
            yield return GroqSpeechClient.SynthesizeAsync(reply, (p, sr) => { pcm = p; outSampleRate = sr; });

            if (pcm == null || pcm.Length == 0)
            {
                Plugin.Log?.LogWarning("GROQ-FLOW observation: TTS produced no audio; reply was shown as text only.");
                yield break;
            }

            Vector3 pos = VoiceCommand.ResolveBuddySpeechPosition();
            BuddyNetworkAudio.QueueHostPcm16(pcm, outSampleRate, pos);
            Plugin.Log?.LogInfo($"GROQ-FLOW observation playback queued: pcmBytes={pcm.Length} sampleRate={outSampleRate}");
        }

        internal static void NotePlayerInteraction()
        {
            LastPlayerInteractionAt = Time.unscaledTime;
            OpenAiRealtimeVoiceClient.BeginPushToTalk();
        }


        internal static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var escaped = new StringBuilder(value.Length + 32);
            foreach (char c in value)
            {
                switch (c)
                {
                    case '\\': escaped.Append("\\\\"); break;
                    case '"': escaped.Append("\\\""); break;
                    case '\n': escaped.Append("\\n"); break;
                    case '\r': escaped.Append("\\r"); break;
                    case '\t': escaped.Append("\\t"); break;
                    default:
                        if (c < 32) escaped.Append("\\u").Append(((int)c).ToString("x4"));
                        else escaped.Append(c);
                        break;
                }
            }
            return escaped.ToString();
        }

        internal static void NoteBuddyLine() => LastBuddyLineAt = Time.unscaledTime;

    }
}
