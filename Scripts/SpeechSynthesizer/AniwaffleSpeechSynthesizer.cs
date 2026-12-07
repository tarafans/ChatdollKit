using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;
using Cysharp.Threading.Tasks;
using ChatdollKit.IO;
using ChatdollKit.Network;

namespace ChatdollKit.SpeechSynthesizer
{
    public class AniwaffleSpeechSynthesizer : SpeechSynthesizerBase
    {
        public bool _IsEnabled = true;
        public override bool IsEnabled
        {
            get
            {
                return _IsEnabled;
            }
            set
            {
                _IsEnabled = value;
            }
        }

        [Header("Aniwaffle Settings")]
        public string BaseUrl = "https://aniwaffle.com";    // https://jp.aniwaffle.com for listeners in Japan
        public string ApiKey;
        public string VoiceId = "builtin_voice_062";
        public string Model = "waffle:0.1-preview";         // Mono models: waffle:0.1-preview, waffle:0.1-flash-preview
        public int SampleRate = 48000;                      // 24000, 44100 or 48000
        public bool Realtime = true;
        public List<VoiceStyle> VoiceStyles = new()
        {
            new VoiceStyle("Joy", "happy"),
            new VoiceStyle("Angry", "angry"),
            new VoiceStyle("Sorrow", "sad"),
            new VoiceStyle("Fun", "happy"),
            new VoiceStyle("Surprised", "surprised"),
        };

        private static readonly string[] emotionTags = { "happy", "sad", "angry", "afraid", "disgusted", "surprised", "embarrassed" };
        private static readonly string[] deliveryTags = { "whispering", "shouting" };
        private static readonly string[] soundTags = { "sighing", "gasping", "sniffing", "laughing", "groaning", "crying", "coughing" };
        private static readonly Regex markupPattern = new Regex(@"<(/?)([A-Za-z][^<>]*)>|\[([^\[\]]*)\]|[\[<\\]|\*+");
        private static readonly Regex emptySpanPattern = new Regex(@"<([a-z]+)>\s*</\1>");

        private ChatdollHttp client;

        private void Start()
        {
            client = new ChatdollHttp(Timeout);
        }

        // Get audio clip from Aniwaffle API
        // https://aniwaffle.com/docs/api-tts
        protected override async UniTask<AudioClip> DownloadAudioClipAsync(string text, Dictionary<string, object> parameters, CancellationToken token)
        {
            if (token.IsCancellationRequested) { return null; };

            var trimmedText = text.Replace(" ", "").Replace("\n", "").Trim();
            if (string.IsNullOrEmpty(trimmedText) || trimmedText == "」") return null;

            // Apply style
            var emotion = string.Empty;
            if (parameters.ContainsKey("style"))
            {
                var voiceStyle = parameters["style"] as string;
                if (!string.IsNullOrEmpty(voiceStyle))
                {
                    foreach (var style in VoiceStyles)
                    {
                        if (style.VoiceStyleValue == voiceStyle)
                        {
                            emotion = style.AniwaffleEmotion;
                            break;
                        }
                    }
                }
            }

            var textToSpeech = ToWaffleText(text, emotion);
            if (string.IsNullOrEmpty(textToSpeech)) return null;

            var url = BaseUrl.TrimEnd('/') + "/v1/tts";
            var headers = new Dictionary<string, string>()
            {
                { "Authorization", $"Bearer {ApiKey}" }
            };
            var payload = new Dictionary<string, object>()
            {
                { "text", textToSpeech },
                { "voice_id", VoiceId },
                { "output_format", $"pcm_{SampleRate}" },
                { "realtime", Realtime }
            };
            if (!string.IsNullOrEmpty(Model))
            {
                payload["model"] = Model;
            }

            // Response body is 16-bit little-endian PCM without header
            var audioResp = await client.PostJsonAsync(url, payload, headers, cancellationToken: token);
            return AudioConverter.PCMToAudioClip(audioResp.Data, 1, SampleRate);
        }

        // Keep Waffle tags, remove other markup and escape literal '[', '<' and '\'.
        // Text arrives here one sentence at a time and a request with an unclosed span is rejected, so spans are
        // balanced within the sentence: a span left open is closed at the end, and the closing tag of a span opened
        // in an earlier sentence wraps the text before it. Spans with nothing to speak are removed.
        private static string ToWaffleText(string text, string emotion)
        {
            var openSpans = new Stack<string>();
            var outerSpans = new List<string>();    // Spans opened in an earlier sentence, outermost first
            var hasOpened = false;
            var waffleText = markupPattern.Replace(text, m =>
            {
                if (m.Groups[2].Success)
                {
                    var tag = m.Groups[2].Value;
                    var isEmotion = emotionTags.Contains(tag);
                    if (!isEmotion && !deliveryTags.Contains(tag)) return string.Empty;

                    if (m.Groups[1].Value == "/")
                    {
                        if (openSpans.Count > 0)
                        {
                            if (openSpans.Peek() != tag) return string.Empty;
                            openSpans.Pop();
                            return m.Value;
                        }
                        // Wrap the text before this tag, if the span can be the outermost one
                        var canWrap = !hasOpened && (outerSpans.Count == 0 || (outerSpans.Count == 1 && isEmotion && !emotionTags.Contains(outerSpans[0])));
                        if (!canWrap) return string.Empty;
                        outerSpans.Insert(0, tag);
                        return m.Value;
                    }

                    // Nesting order is emotion then delivery, one of each
                    var canOpen = openSpans.Count == 0 || (openSpans.Count == 1 && emotionTags.Contains(openSpans.Peek()) && !isEmotion);
                    if (!canOpen) return string.Empty;
                    openSpans.Push(tag);
                    hasOpened = true;
                    return m.Value;
                }
                if (m.Groups[3].Success)
                {
                    return soundTags.Contains(m.Groups[3].Value) ? m.Value : string.Empty;
                }
                return m.Value.StartsWith("*") ? string.Empty : "\\" + m.Value;
            }).Trim();

            waffleText = string.Concat(outerSpans.Select(tag => $"<{tag}>")) + waffleText;
            while (openSpans.Count > 0)
            {
                waffleText += $"</{openSpans.Pop()}>";
            }

            string previousText;
            do
            {
                previousText = waffleText;
                waffleText = emptySpanPattern.Replace(waffleText, string.Empty);
            } while (waffleText != previousText);

            waffleText = waffleText.Trim();
            if (string.IsNullOrEmpty(waffleText))
            {
                return string.Empty;
            }

            var canWrapWithEmotion = !Regex.IsMatch(waffleText, "</[a-z]+>") && (emotionTags.Contains(emotion) || deliveryTags.Contains(emotion));
            return canWrapWithEmotion ? $"<{emotion}>{waffleText}</{emotion}>" : waffleText;
        }

        [Serializable]
        public class VoiceStyle
        {
            public string VoiceStyleValue;
            public string AniwaffleEmotion;

            public VoiceStyle(string voiceStyleValue, string aniwaffleEmotion)
            {
                VoiceStyleValue = voiceStyleValue;
                AniwaffleEmotion = aniwaffleEmotion;
            }
        }
    }
}
