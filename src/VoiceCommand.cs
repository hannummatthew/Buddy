using System;
using System.Collections;
using UnityEngine;

namespace LethalAICrewmate
{
    /// <summary>
    /// Host push-to-talk capture for the single gpt-realtime-2.1-mini speech-to-speech path.
    /// Audio is streamed to the persistent host Realtime session while the key is held; releasing
    /// the key only commits the already-uploaded input buffer and starts the response.
    /// </summary>
    public static class VoiceCommand
    {
        private const int RequestedSampleRate = 16000;
        private static bool _recording;
        private static string _micDevice;
        private static AudioClip _clip;
        private static float _startedAt;
        private static float _hintCooldown;
        private static float _lastPttTime;
        private static KeyCode _recordingKey;
        private static ulong _streamId;
        private static int _lastSampleFrame;
        private static float _streamGain;
        private static double _inputSquares;
        private static long _inputFrames;

        public static void Tick()
        {
            try
            {
                bool groqMode = Plugin.GroqVoiceMode?.Value == true;

                if (!groqMode && Plugin.VoiceEnabled?.Value != true)
                    OpenAiRealtimeVoiceClient.AbortAllStreamingVoices();

                if (_recording)
                {
                    bool stillValid = Plugin.VoiceEnabled?.Value == true && CrewmateSpawner.IsHost() &&
                                       CrewmateSpawner.CanTalkToBuddy &&
                                       (groqMode ? GroqSecrets.HasKey : OpenAiSecrets.HasKey);
                    if (!stillValid)
                    {
                        AbortRecord("Voice capture stopped because Buddy is no longer available.");
                        return;
                    }

                    // Groq's REST endpoints have nothing to stream to mid-recording (unlike the
                    // OpenAI Realtime WebSocket session) -- the whole clip is read and uploaded once,
                    // after the key is released, so there is no per-tick flush in Groq mode.
                    if (!groqMode) FlushStreamingAudio(false);

                    if (InputCompat.GetKeyUp(_recordingKey) ||
                        Time.unscaledTime - _startedAt >= Mathf.Clamp(Plugin.VoiceMaxSeconds?.Value ?? 6f, 1f, 12f))
                    {
                        _lastPttTime = Time.unscaledTime;
                        if (groqMode) EndRecordAndCommitGroq();
                        else EndRecordAndCommit();
                    }
                    return;
                }

                bool hasKey = groqMode ? GroqSecrets.HasKey : OpenAiSecrets.HasKey;
                if (Plugin.VoiceEnabled?.Value != true || !CrewmateSpawner.IsHost() ||
                    !CrewmateSpawner.CanTalkToBuddy || !hasKey || IsTextInputFocused()) return;

                KeyCode primary = Plugin.VoiceKey?.Value ?? KeyCode.B;
                KeyCode alternate = Plugin.VoiceAlternateKey?.Value ?? KeyCode.None;
                if (!(InputCompat.GetKeyDown(primary) ||
                    (alternate != KeyCode.None && alternate != primary && InputCompat.GetKeyDown(alternate)))) return;
                if (Time.unscaledTime - _lastPttTime < 0.35f) return;

                _recordingKey = InputCompat.GetKeyDown(primary) ? primary : alternate;
                float maxSec = Mathf.Clamp(Plugin.VoiceMaxSeconds?.Value ?? 6f, 1f, 12f);
                if (groqMode) BeginRecordGroq(maxSec);
                else BeginRecord(maxSec);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError("VoiceCommand.Tick: " + ex.Message);
                AbortRecord(null);
            }
        }

        private static bool IsTextInputFocused()
        {
            try { return HUDManager.Instance?.chatTextField?.isFocused == true; }
            catch { return false; }
        }

        private static void BeginRecord(float maxSec)
        {
            try
            {
                LlmClient.NotePlayerInteraction();

                int playerId = 0;
                string playerName = "Player";
                var local = StartOfRound.Instance?.localPlayerController;
                if (local != null)
                {
                    playerId = (int)local.playerClientId;
                    playerName = local.playerUsername ?? "Player";
                }

                if (!OpenAiRealtimeVoiceClient.TryBeginStreamingVoice(playerId, playerName, out _streamId))
                {
                    MaybeHint("Buddy is already listening to someone else.");
                    return;
                }

                try
                {
                    if (!string.IsNullOrEmpty(_micDevice) || _clip != null) Microphone.End(_micDevice);
                }
                catch { }

                _micDevice = MicrophoneCapture.ResolveConfiguredDevice();
                VoiceCoexistence.BeginBuddyCapture(_micDevice);
                int length = Mathf.Clamp(Mathf.CeilToInt(maxSec) + 1, 2, 13);
                _clip = Microphone.Start(_micDevice, false, length, RequestedSampleRate);
                if (_clip == null)
                {
                    VoiceCoexistence.EndBuddyCapture();
                    OpenAiRealtimeVoiceClient.AbortStreamingVoice(_streamId);
                    _streamId = 0;
                    MaybeHint("Microphone failed to start.");
                    return;
                }

                _recording = true;
                _startedAt = Time.unscaledTime;
                _lastSampleFrame = 0;
                _streamGain = 0f;
                _inputSquares = 0d;
                _inputFrames = 0;
                Plugin.Log?.LogInfo("Voice PTT streaming started.");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError("BeginRecord: " + ex);
                AbortRecord(null);
            }
        }

        private static void BeginRecordGroq(float maxSec)
        {
            try
            {
                LlmClient.NotePlayerInteraction();

                try
                {
                    if (!string.IsNullOrEmpty(_micDevice) || _clip != null) Microphone.End(_micDevice);
                }
                catch { }

                _micDevice = MicrophoneCapture.ResolveConfiguredDevice();
                VoiceCoexistence.BeginBuddyCapture(_micDevice);
                int length = Mathf.Clamp(Mathf.CeilToInt(maxSec) + 1, 2, 13);
                _clip = Microphone.Start(_micDevice, false, length, RequestedSampleRate);
                if (_clip == null)
                {
                    VoiceCoexistence.EndBuddyCapture();
                    MaybeHint("Microphone failed to start.");
                    return;
                }

                _recording = true;
                _startedAt = Time.unscaledTime;
                Plugin.Log?.LogInfo("GROQ-VOICE PTT recording started.");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError("BeginRecordGroq: " + ex);
                AbortRecord(null);
            }
        }

        /// <summary>
        /// Groq's STT/decision/TTS endpoints are plain request/response REST calls, not a persistent
        /// session, so (unlike EndRecordAndCommit's live-streamed OpenAI path) the whole clip is read
        /// out of the AudioClip in one shot here, then handed to RunGroqVoiceTurn as a background
        /// coroutine so releasing the push-to-talk key never blocks a frame.
        /// </summary>
        private static void EndRecordAndCommitGroq()
        {
            if (!_recording) return;
            try
            {
                float duration = Time.unscaledTime - _startedAt;
                int position = Microphone.GetPosition(_micDevice);
                try { Microphone.End(_micDevice); } catch { }
                VoiceCoexistence.EndBuddyCapture();

                if (_clip == null || position < RequestedSampleRate / 5 || duration < 0.35f)
                {
                    Plugin.Log?.LogInfo("GROQ-VOICE capture too short; discarded.");
                    CleanupCapture();
                    return;
                }

                int channels = Mathf.Max(1, _clip.channels);
                var interleaved = new float[position * channels];
                if (!_clip.GetData(interleaved, 0))
                {
                    Plugin.Log?.LogWarning("GROQ-VOICE: failed reading captured clip data.");
                    CleanupCapture();
                    return;
                }

                var mono = new float[position];
                double squares = 0d;
                for (int i = 0; i < position; i++)
                {
                    float sum = 0f;
                    for (int c = 0; c < channels; c++) sum += interleaved[i * channels + c];
                    mono[i] = sum / channels;
                    squares += mono[i] * mono[i];
                }
                float rms = (float)Math.Sqrt(squares / Math.Max(1, position));

                int playerId = 0;
                string playerName = "Player";
                var local = StartOfRound.Instance?.localPlayerController;
                if (local != null)
                {
                    playerId = (int)local.playerClientId;
                    playerName = local.playerUsername ?? "Player";
                }

                var host = Plugin.Host;
                CleanupCapture();

                if (!VoiceSignalMath.HasUsableSignal(rms))
                {
                    Plugin.Log?.LogInfo($"GROQ-VOICE capture contained no usable signal (rms={rms:F5}).");
                    MaybeHint("Buddy heard silence. Set Voice.InputDevice if Windows chose the wrong mic.");
                    return;
                }

                if (host == null)
                {
                    Plugin.Log?.LogWarning("GROQ-VOICE: Plugin.Host is unavailable, cannot run the Groq voice turn.");
                    return;
                }

                Plugin.Log?.LogInfo($"GROQ-VOICE committed capture duration={duration:F2}s samples={position} rms={rms:F5}");
                host.StartCoroutine(RunGroqVoiceTurn(mono, RequestedSampleRate, playerId, playerName));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError("EndRecordAndCommitGroq: " + ex);
                CleanupCapture();
            }
        }

        private static IEnumerator RunGroqVoiceTurn(float[] monoSamples, int sampleRate, int playerId, string playerName)
        {
            string transcript = null;
            yield return GroqSpeechClient.TranscribeAsync(monoSamples, sampleRate, r => transcript = r);

            if (string.IsNullOrWhiteSpace(transcript))
            {
                Plugin.Log?.LogInfo("GROQ-VOICE: empty/failed transcript, ending turn.");
                yield break;
            }
            Plugin.Log?.LogInfo($"GROQ-VOICE transcript: {transcript}");

            // Voice push-to-talk is always a direct address, same as the OpenAI Realtime path.
            BuddySocialIntelligence.NoteSpeech(playerId, playerName, true);
            BuddyRelationships.NoteAddressing(playerName);

            string reply = null;
            yield return GroqDecisionClient.DecideAsync(playerName, playerId, transcript, r => reply = r);

            if (string.IsNullOrWhiteSpace(reply))
            {
                Plugin.Log?.LogInfo("GROQ-VOICE: no spoken reply produced for this turn.");
                yield break;
            }

            try { HUDManager.Instance.AddChatMessage(reply, Plugin.CrewmateName?.Value ?? "Buddy"); }
            catch (Exception ex) { Plugin.Log?.LogWarning($"GROQ-VOICE caption display: {ex.Message}"); }

            LlmClient.NoteBuddyLine();
            BuddyConversationMemory.Remember(playerName, transcript, reply);

            byte[] pcm = null;
            int outSampleRate = 0;
            yield return GroqSpeechClient.SynthesizeAsync(reply, (p, sr) => { pcm = p; outSampleRate = sr; });

            if (pcm == null || pcm.Length == 0)
            {
                Plugin.Log?.LogWarning("GROQ-VOICE: TTS produced no audio; reply was shown as text only.");
                yield break;
            }

            Vector3 pos = ResolveBuddySpeechPosition();
            BuddyNetworkAudio.QueueHostPcm16(pcm, outSampleRate, pos);
            Plugin.Log?.LogInfo($"GROQ-VOICE playback queued: pcmBytes={pcm.Length} sampleRate={outSampleRate}");
        }

        internal static Vector3 ResolveBuddySpeechPosition()
        {
            try
            {
                var primary = CrewmateRegistry.GetPrimary();
                if (primary?.Enemy != null) return primary.Enemy.transform.position + Vector3.up * 1.6f;
            }
            catch { }
            return Vector3.zero;
        }

        private static void FlushStreamingAudio(bool flushTail)
        {
            if (!_recording || _clip == null || _streamId == 0) return;
            int position = Microphone.GetPosition(_micDevice);
            if (position < 0) return;
            if (position < _lastSampleFrame)
            {
                Plugin.Log?.LogWarning("Microphone position wrapped; aborting Buddy capture.");
                AbortRecord("Buddy's microphone reset mid-capture. Try again.");
                return;
            }

            int available = position - _lastSampleFrame;
            int preferred = StreamingMicCapture.RecommendedSourceFrames(_clip);
            while (available >= preferred || (flushTail && available >= 2))
            {
                int frames = available >= preferred ? preferred : available;
                byte[] pcm = StreamingMicCapture.EncodeChunk(
                    _clip, _lastSampleFrame, frames, ref _streamGain,
                    out float inputRms, out float outputRms);
                _lastSampleFrame += frames;
                available -= frames;
                if (pcm == null || pcm.Length < 4) continue;

                _inputSquares += inputRms * inputRms * frames;
                _inputFrames += frames;
                if (!OpenAiRealtimeVoiceClient.AppendStreamingVoice(_streamId, pcm))
                {
                    Plugin.Log?.LogWarning("Realtime input stream stopped accepting microphone audio.");
                    AbortRecord("Buddy's live voice stream stopped. Try again.");
                    return;
                }

                Plugin.Log?.LogDebug($"Buddy live mic chunk bytes={pcm.Length} inRms={inputRms:F5} outRms={outputRms:F4}.");
            }
        }

        private static void EndRecordAndCommit()
        {
            if (!_recording) return;
            try
            {
                FlushStreamingAudio(true);
                if (!_recording) return;
                float duration = Time.unscaledTime - _startedAt;
                try { Microphone.End(_micDevice); } catch { }
                VoiceCoexistence.EndBuddyCapture();

                float cumulativeRms = _inputFrames > 0
                    ? (float)Math.Sqrt(_inputSquares / _inputFrames)
                    : 0f;
                if (_clip == null || _inputFrames < RequestedSampleRate / 5 || duration < 0.35f)
                {
                    Plugin.Log?.LogInfo("Voice stream too short; discarded.");
                    OpenAiRealtimeVoiceClient.AbortStreamingVoice(_streamId);
                    return;
                }
                if (!VoiceSignalMath.HasUsableSignal(cumulativeRms))
                {
                    Plugin.Log?.LogInfo($"Voice stream contained no usable signal (rms={cumulativeRms:F5}).");
                    OpenAiRealtimeVoiceClient.AbortStreamingVoice(_streamId);
                    MaybeHint("Buddy heard silence. Set Voice.InputDevice if Windows chose the wrong mic.");
                    return;
                }

                if (!OpenAiRealtimeVoiceClient.EndStreamingVoice(_streamId))
                    MaybeHint("Buddy couldn't finish the Realtime turn. Try again.");
                else
                    Plugin.Log?.LogInfo($"Committed live Realtime voice turn duration={duration:F2}s inputRms={cumulativeRms:F5}.");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError("EndRecordAndCommit: " + ex);
                OpenAiRealtimeVoiceClient.AbortStreamingVoice(_streamId);
            }
            finally
            {
                CleanupCapture();
            }
        }

        private static void AbortRecord(string hint)
        {
            if (_streamId != 0) OpenAiRealtimeVoiceClient.AbortStreamingVoice(_streamId);
            try { Microphone.End(_micDevice); } catch { }
            try { VoiceCoexistence.EndBuddyCapture(); } catch { }
            CleanupCapture();
            if (!string.IsNullOrEmpty(hint)) MaybeHint(hint);
        }

        private static void CleanupCapture()
        {
            _recording = false;
            _streamId = 0;
            _lastSampleFrame = 0;
            _streamGain = 0f;
            _inputSquares = 0d;
            _inputFrames = 0;
            if (_clip != null)
            {
                AudioClip old = _clip;
                _clip = null;
                try { UnityEngine.Object.Destroy(old); } catch { }
            }
        }

        private static void MaybeHint(string message)
        {
            if (Time.unscaledTime < _hintCooldown) return;
            _hintCooldown = Time.unscaledTime + 3f;
            try { HUDManager.Instance?.DisplayTip("Buddy", message, false, false, "BuddyTip"); }
            catch { Plugin.Log?.LogInfo(message); }
        }
    }
}
