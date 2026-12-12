using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace LethalAICrewmate
{
    /// <summary>
    /// Host-side Groq speech endpoints for GroqVoiceMode: Whisper speech-to-text for push-to-talk
    /// capture, and playai-tts text-to-speech for Buddy's spoken reply. Both are plain REST calls
    /// (unlike OpenAI Realtime's persistent WebSocket session), so a full clip is captured locally
    /// and uploaded once per turn rather than streamed chunk-by-chunk while recording.
    /// </summary>
    internal static class GroqSpeechClient
    {
        private const string TranscriptionEndpoint = "https://api.groq.com/openai/v1/audio/transcriptions";
        private const string SpeechEndpoint = "https://api.groq.com/openai/v1/audio/speech";
        private const string TranscriptionModel = "whisper-large-v3-turbo";
        // Groq retired playai-tts in favor of Canopy Labs' Orpheus models.
        private const string TtsModel = "canopylabs/orpheus-v1-english";
        private const string TtsVoice = "austin";

        /// <summary>
        /// Encodes the given mono float samples as a 16-bit PCM WAV file and uploads it to Groq's
        /// Whisper transcription endpoint. Calls <paramref name="onResult"/> with the transcript, or
        /// null on any failure (no key, request failure, empty transcript).
        /// </summary>
        internal static IEnumerator TranscribeAsync(float[] monoSamples, int sampleRate, Action<string> onResult)
        {
            Plugin.Log?.LogInfo($"GROQ-VOICE TranscribeAsync START samples={monoSamples?.Length ?? 0} sampleRate={sampleRate} hasKey={GroqSecrets.HasKey}");

            if (!GroqSecrets.HasKey || monoSamples == null || monoSamples.Length == 0)
            {
                onResult?.Invoke(null);
                yield break;
            }

            byte[] pcm16 = FloatToPcm16(monoSamples);
            byte[] wav = EncodeWav(pcm16, sampleRate, 1);

            var form = new List<IMultipartFormSection>
            {
                new MultipartFormFileSection("file", wav, "buddy-ptt.wav", "audio/wav"),
                new MultipartFormDataSection("model", TranscriptionModel)
            };

            using (var uwr = UnityWebRequest.Post(TranscriptionEndpoint, form))
            {
                uwr.SetRequestHeader("Authorization", "Bearer " + GroqSecrets.CurrentKey);
                uwr.timeout = 20;

                Plugin.Log?.LogInfo($"GROQ-VOICE Transcribe: POSTing {wav.Length} WAV bytes to {TranscriptionEndpoint}");
                yield return uwr.SendWebRequest();
                Plugin.Log?.LogInfo($"GROQ-VOICE Transcribe: result={uwr.result} responseCode={uwr.responseCode} error={uwr.error}");

                if (uwr.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log?.LogWarning($"Groq transcription failed (HTTP {uwr.responseCode}, {uwr.error}): {uwr.downloadHandler?.text}");
                    onResult?.Invoke(null);
                    yield break;
                }

                string response = uwr.downloadHandler.text;
                string text = ExtractJsonStringField(response, "text");
                Plugin.Log?.LogInfo($"GROQ-VOICE Transcribe result: {text ?? "(null)"}");
                onResult?.Invoke(text);
            }
        }

        /// <summary>
        /// Sends <paramref name="text"/> to Groq's playai-tts endpoint and calls
        /// <paramref name="onResult"/> with mono PCM16 bytes + the WAV's own sample rate, or
        /// (null, 0) on any failure. Requires accepting the playai-tts model terms once at
        /// console.groq.com -- a Groq account restriction, not something this client can work around.
        /// </summary>
        internal static IEnumerator SynthesizeAsync(string text, Action<byte[], int> onResult)
        {
            Plugin.Log?.LogInfo($"GROQ-VOICE SynthesizeAsync START textLen={text?.Length ?? 0}");

            if (!GroqSecrets.HasKey || string.IsNullOrWhiteSpace(text))
            {
                onResult?.Invoke(null, 0);
                yield break;
            }

            string bodyJson = "{\"model\":\"" + TtsModel + "\",\"voice\":\"" + TtsVoice +
                               "\",\"input\":\"" + LlmClient.Escape(text) + "\",\"response_format\":\"wav\"}";
            byte[] bodyRaw = Encoding.UTF8.GetBytes(bodyJson);

            using (var uwr = new UnityWebRequest(SpeechEndpoint, "POST"))
            {
                uwr.uploadHandler = new UploadHandlerRaw(bodyRaw);
                uwr.downloadHandler = new DownloadHandlerBuffer();
                uwr.SetRequestHeader("Content-Type", "application/json");
                uwr.SetRequestHeader("Authorization", "Bearer " + GroqSecrets.CurrentKey);
                uwr.timeout = 20;

                Plugin.Log?.LogInfo("GROQ-VOICE Synthesize: calling SendWebRequest() now...");
                yield return uwr.SendWebRequest();
                Plugin.Log?.LogInfo($"GROQ-VOICE Synthesize: result={uwr.result} responseCode={uwr.responseCode} error={uwr.error} downloadedBytes={uwr.downloadedBytes}");

                if (uwr.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log?.LogWarning($"Groq TTS failed (HTTP {uwr.responseCode}, {uwr.error}): {uwr.downloadHandler?.text}");
                    onResult?.Invoke(null, 0);
                    yield break;
                }

                byte[] wavBytes = uwr.downloadHandler.data;
                if (!TryDecodeWav(wavBytes, out byte[] pcm, out int sampleRate, out int channels))
                {
                    string hex = wavBytes != null
                        ? BitConverter.ToString(wavBytes, 0, Math.Min(64, wavBytes.Length))
                        : "(null)";
                    string ascii = wavBytes != null
                        ? Encoding.ASCII.GetString(wavBytes, 0, Math.Min(16, wavBytes.Length))
                        : "(null)";
                    Plugin.Log?.LogWarning($"Groq TTS: failed to parse WAV response ({wavBytes?.Length ?? 0} bytes). First16Ascii=[{ascii}] First64Hex={hex}");
                    onResult?.Invoke(null, 0);
                    yield break;
                }

                if (channels > 1) pcm = DownmixToMono(pcm, channels);
                Plugin.Log?.LogInfo($"GROQ-VOICE Synthesize decoded: pcmBytes={pcm.Length} sampleRate={sampleRate} channels={channels}");
                onResult?.Invoke(pcm, sampleRate);
            }
        }

        private static byte[] FloatToPcm16(float[] samples)
        {
            var pcm = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                float s = Mathf.Clamp(samples[i], -1f, 1f);
                short v = (short)Mathf.RoundToInt(s * short.MaxValue);
                pcm[i * 2] = (byte)(v & 0xFF);
                pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
            }
            return pcm;
        }

        private static byte[] EncodeWav(byte[] pcm16, int sampleRate, int channels)
        {
            int byteRate = sampleRate * channels * 2;
            short blockAlign = (short)(channels * 2);
            int dataLength = pcm16.Length;

            using (var ms = new MemoryStream(44 + dataLength))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write(36 + dataLength);
                w.Write(Encoding.ASCII.GetBytes("WAVE"));
                w.Write(Encoding.ASCII.GetBytes("fmt "));
                w.Write(16);
                w.Write((short)1); // PCM
                w.Write((short)channels);
                w.Write(sampleRate);
                w.Write(byteRate);
                w.Write(blockAlign);
                w.Write((short)16); // bits per sample
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write(dataLength);
                w.Write(pcm16);
                return ms.ToArray();
            }
        }

        /// <summary>Minimal RIFF/WAVE parser: walks chunks looking for "fmt " and "data". 16-bit PCM only.</summary>
        private static bool TryDecodeWav(byte[] wav, out byte[] pcm, out int sampleRate, out int channels)
        {
            pcm = null; sampleRate = 0; channels = 0;
            if (wav == null || wav.Length < 44) return false;
            if (wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F') return false;

            try
            {
                int pos = 12;
                int bitsPerSample = 0;
                while (pos + 8 <= wav.Length)
                {
                    string chunkId = Encoding.ASCII.GetString(wav, pos, 4);
                    int chunkSize = BitConverter.ToInt32(wav, pos + 4);
                    int dataStart = pos + 8;
                    if (chunkId == "fmt " && dataStart + 16 <= wav.Length)
                    {
                        channels = BitConverter.ToInt16(wav, dataStart + 2);
                        sampleRate = BitConverter.ToInt32(wav, dataStart + 4);
                        bitsPerSample = BitConverter.ToInt16(wav, dataStart + 14);
                    }
                    else if (chunkId == "data")
                    {
                        if (bitsPerSample != 16) return false;
                        // Streamed/piped WAV writers (ffmpeg's libavformat, which produced this
                        // response per its "LIST/INFO .../Lavf" chunk) often don't know the final
                        // size up front and write the RIFF/data size fields as 0xFFFFFFFF. Treat an
                        // invalid or too-large size as "the rest of the file" instead of trusting it.
                        int remaining = wav.Length - dataStart;
                        int dataLen = (chunkSize < 0 || chunkSize > remaining) ? remaining : chunkSize;
                        pcm = new byte[dataLen];
                        Array.Copy(wav, dataStart, pcm, 0, dataLen);
                        return true;
                    }
                    // Chunk sizes can be unreliable in the same streamed-WAV case; if this chunk's
                    // declared size would run past the end of the buffer, stop walking rather than
                    // compute a bogus next offset (or loop forever on a corrupt/truncated chunk).
                    if (chunkSize < 0 || dataStart + chunkSize > wav.Length) return false;
                    pos = dataStart + chunkSize + (chunkSize % 2);
                }
                return false;
            }
            catch { return false; }
        }

        private static byte[] DownmixToMono(byte[] pcm, int channels)
        {
            int sampleCount = pcm.Length / 2 / channels;
            var mono = new byte[sampleCount * 2];
            for (int i = 0; i < sampleCount; i++)
            {
                int sum = 0;
                for (int c = 0; c < channels; c++)
                    sum += BitConverter.ToInt16(pcm, (i * channels + c) * 2);
                short avg = (short)(sum / channels);
                byte[] bytes = BitConverter.GetBytes(avg);
                mono[i * 2] = bytes[0];
                mono[i * 2 + 1] = bytes[1];
            }
            return mono;
        }

        private static string ExtractJsonStringField(string json, string key)
        {
            int keyAt = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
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
