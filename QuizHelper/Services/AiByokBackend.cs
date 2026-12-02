#if AI_BYOK
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;

namespace QuizHelper.Services
{
    /// <summary>
    /// 일반판(내 키): 우리 서버(/api/ask)를 거치지 않고, 사용자가 넣은 자기 Claude API 키로 Claude를 직접 부른다.
    /// 키는 이 PC에만 있고(DPAPI 암호화) Anthropic 말고는 어디로도 보내지 않는다. 요금은 키 주인이 낸다.
    ///
    /// 프롬프트·모델·답 고르는 규칙은 서버(qplay_search/api/ask.js)의 askClaude / askClaudeVision 을 그대로 옮긴 것.
    /// Claude 키만 있으면 OX·보기 문제도 처음부터 Claude가 답한다 (서버의 '두 번째 의견' 경로).
    /// TypeSafe(Jev) 키도 넣었으면 AI판과 같은 흐름: Jev가 먼저 답하고, 자신 없을 때만 Claude가 확인한다.
    /// </summary>
    internal static class AiByokBackend
    {
        private const string FallbackBeta = "server-side-fallback-2026-07-01";
        private const string SheetGaro = "가로세로";
        private const string SheetKkong = "꽁꽁";

        private static AnthropicClient? _client;
        private static string _clientKey = string.Empty;
        private static readonly object _clientLock = new();

        private static AnthropicClient Client(string key)
        {
            lock (_clientLock)
            {
                if (_client == null || _clientKey != key)
                {
                    _client = new AnthropicClient { ApiKey = key, Timeout = TimeSpan.FromSeconds(15), MaxRetries = 1 };
                    _clientKey = key;
                }
                return _client;
            }
        }

        // ===== 오류 → 화면이 아는 코드 =====

        /// <summary>마지막 오류 원문 (문제 추적용)</summary>
        internal static string LastError { get; private set; } = string.Empty;

        private static string ErrorCode(Exception e)
        {
            LastError = e.GetType().Name + ": " + e.Message;
            System.Diagnostics.Debug.WriteLine("[AI] " + LastError);
            switch (e)
            {
                case AnthropicUnauthorizedException:
                    return "bad-password";          // 키가 틀렸거나 지워짐
                case AnthropicForbiddenException:
                    return "forbidden";             // 키는 맞지만 이 모델을 쓸 권한이 없음
                case AnthropicRateLimitException:
                    return "rate-limited";
                case AnthropicBadRequestException bad when bad.Message.Contains("credit balance", StringComparison.OrdinalIgnoreCase):
                    return "no-credit";             // 충전한 크레딧을 다 씀
                case AnthropicApiException:
                    return "ai-failed";
                case InvalidOperationException:
                    return "ai-failed";             // 답을 못 읽음 (우리 쪽 판정)
                default:
                    return "network:" + e.GetType().Name;
            }
        }

        private static AiReply Fail(string error) => new AiReply { HttpOk = true, Ok = false, Error = error };

        /// <summary>키가 살아 있는지만 확인 (요금 없음). 맞으면 빈 문자열.</summary>
        public static async Task<string> VerifyAsync(string key)
        {
            try
            {
                await Client(key).Models.Retrieve("claude-haiku-5-5").ConfigureAwait(false);
                return string.Empty;
            }
            catch (Exception e)
            {
                return ErrorCode(e);
            }
        }

        /// <summary>첫 질문이 늦지 않게 Anthropic 연결을 미리 열어 둔다 (요금 없음)</summary>
        public static async Task WarmAsync(string key)
        {
            try { await Client(key).Models.Retrieve("claude-haiku-5-5").ConfigureAwait(false); }
            catch { /* 오프라인 등: 무시 */ }
        }

        // ===== 글자 다듬기 (서버 ask.js 와 같은 규칙) =====

        private static string Clean(string? value, int max)
        {
            string s = Regex.Replace(value ?? string.Empty, @"[\u0000-\u001f\u007f]", " ");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s.Length > max ? s.Substring(0, max) : s;
        }

        private static string Compact(string s) => Regex.Replace(s ?? string.Empty, "[^가-힣A-Za-z0-9]", "");

        /// <summary>문제에 적힌 글자 수: 꽁꽁 "(4 글자 )", 가로세로 "OO거리"의 동그라미</summary>
        private static int? AnswerLength(string question)
        {
            var m = Regex.Match(question, @"\(\s*(\d{1,2})\s*글\s*자\s*\)");
            if (m.Success) return int.Parse(m.Groups[1].Value);
            var o = Regex.Match(question, "[O○◯]{2,}");
            return o.Success ? o.Value.Length : null;
        }

        /// <summary>답이 길게 오면 글자 수에 맞는 낱말만 골라낸다 ("임상시험입니다" → "임상시험")</summary>
        private static string FitLength(string answer, int? n)
        {
            if (n == null) return answer;
            if (Compact(answer).Length == n) return Compact(answer);
            var words = Regex.Split(answer, @"[\s,.·()'""“”‘’/:;!?~*]+").Select(Compact).Where(w => w.Length > 0).ToList();
            string? exact = words.FirstOrDefault(w => w.Length == n);
            if (exact != null) return exact;
            string c = Compact(answer);
            if (c.Length > n && Regex.IsMatch(c.Substring(0, n.Value), "^[가-힣]+$")
                && Regex.IsMatch(c.Substring(n.Value), "^(입니다|이다|이에요|예요|요|임|다)$"))
                return c.Substring(0, n.Value); // 어미만 붙은 경우
            return answer;
        }

        private static string TextOf(BetaMessage response)
        {
            // 안전 필터가 거절한 답은 쓰지 않는다
            if (response.StopReason != null && response.StopReason.ToString()!.Contains("refusal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("claude-refusal");
            var parts = new List<string>();
            foreach (var block in response.Content)
            {
                if (block.TryPickText(out BetaTextBlock? text) && text != null) parts.Add(text.Text);
            }
            return string.Concat(parts).Trim();
        }

        // ===== 글자로 묻기 =====

        /// <summary>
        /// 모델 (서버에서 족보 문제로 잰 결과 그대로):
        ///   OX·보기 문제 → Opus 5.5 빠른 모드, effort low (보기 100문제 중 93 정답, 중앙 0.9초)
        ///   주관식 → Sonnet 5.5, effort low
        /// 생각(thinking)은 끄지 않는다 — 끄면 정답률이 크게 떨어진다.
        /// </summary>
        private static async Task<string> AskClaudeAsync(string key, string sheet, string question, Dictionary<string, string>? choices, bool isOx)
        {
            int? n = (choices == null && !isOx) ? AnswerLength(question) : null;
            string hint = (sheet == SheetGaro ? " 뜻풀이에 맞는 낱말을 답하라." : "")
                + (n != null ? $" 정답은 정확히 {n}글자(띄어쓰기 없이)인 낱말이다. {n}글자 낱말 하나만 출력하고 다른 말·조사·설명·문장부호는 절대 붙이지 마라." : "");
            string content = $"문제: {question}";
            string rule = "정답 낱말이나 짧은 구절 하나만 출력하고 설명은 하지 마라.";
            if (isOx)
            {
                content += "\n진술이 맞으면 O, 틀리면 X.";
                rule = "O 또는 X 한 글자만 출력하라. 설명·이유는 절대 덧붙이지 마라.";
            }
            else if (choices != null)
            {
                content += "\n보기:\n" + string.Join("\n", choices.Select(kv => $"{kv.Key}. {kv.Value}"));
                rule = "정답 보기의 번호 숫자 하나만 출력하라. 설명·이유는 절대 덧붙이지 마라.";
            }
            string system = $"너는 한국어 퀴즈 정답을 맞히는 도우미다. {rule}{hint} 문제가 \"아닌 것/않는 것/틀린 것\"을 물으면 조건에 맞지 않는 보기를 골라라. 모르면 가장 그럴듯한 답을 하나 내라. 답은 한국어(한글)로 써라.";

            bool fast = isOx || choices != null;
            string model = fast ? "claude-opus-5-5" : "claude-sonnet-5-5";
            var client = Client(key);

            MessageCreateParams Params(string userContent, bool withSpeed)
            {
                var p = new MessageCreateParams
                {
                Model = model,
                MaxTokens = 3000,
                OutputConfig = new BetaOutputConfig { Effort = Effort.Low },
                System = system,
                Messages = new List<BetaMessageParam> { new BetaUserMessageParam { Content = userContent } },
                // 안전 필터가 드물게 거절하면 Anthropic 서버가 다른 모델로 바로 이어서 답한다
                Betas = new List<Anthropic.Core.ApiEnum<string, Anthropic.Models.Beta.AnthropicBeta>> { FallbackBeta },
                Fallbacks = new Default(),
                };
                return withSpeed ? p with { Speed = Speed.Fast } : p;
            }

            async Task<string> Ask(string userContent)
            {
                BetaMessage response;
                try
                {
                    response = await client.Beta.Messages.Create(Params(userContent, fast)).ConfigureAwait(false);
                }
                catch (AnthropicRateLimitException) when (fast)
                {
                    // 빠른 모드는 한도가 따로라서, 한도에 걸리면 보통 속도로 한 번 더 묻는다
                    response = await client.Beta.Messages.Create(Params(userContent, false)).ConfigureAwait(false);
                }
                string text = TextOf(response);
                var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                // 답을 첫 줄에 짧게 쓰고 그 아래 설명을 덧붙일 때가 있다 → 첫 줄이 짧으면 첫 줄이 답
                string head = Regex.Replace(lines.FirstOrDefault() ?? string.Empty, "[*_`]", "");
                string pick = (isOx || choices != null) && lines.Count > 1 && head.Length <= 12 ? lines[0] : (lines.LastOrDefault() ?? string.Empty);
                pick = Regex.Replace(pick, @"^(정답|답)\s*[:：]\s*", "");
                pick = Regex.Replace(pick, "[*_`]", "");
                pick = Regex.Replace(pick, "[.。]$", "");
                return FitLength(Clean(pick, 60), n);
            }

            string answer = await Ask(content).ConfigureAwait(false);
            // 글자 수가 안 맞으면 한 번만 다시 묻는다 (예: (4 글자) 문제에 '정치인')
            if (n != null && answer.Length > 0 && Compact(answer).Length != n)
            {
                string retry = string.Empty;
                try
                {
                    retry = await Ask($"{content}\n\n주의: \"{answer}\"는 {Compact(answer).Length}글자라서 오답이다. 정답은 정확히 {n}글자다. {n}글자 낱말 하나만 답하라.").ConfigureAwait(false);
                }
                catch { /* 다시 묻기 실패: 처음 답을 쓴다 */ }
                if (retry.Length > 0 && Compact(retry).Length == n) answer = retry;
            }
            if (answer.Length == 0) throw new InvalidOperationException("claude-empty");
            return answer;
        }

        public static async Task<AiReply> AskTextAsync(string key, string sheet, AiQuestion q)
        {
            try
            {
                bool isOx = sheet == AiAskService.SheetOx;
                string question = Clean(q.Question, 300);
                if (isOx) question = AiAskService.StripQuizTail(question);
                if (Regex.Replace(question, @"\s", "").Length < 4) return Fail("too-short");

                var choices = new Dictionary<string, string>();
                foreach (var kv in q.Choices.Take(6))
                {
                    string value = Clean(kv.Value, 60);
                    if (Regex.IsMatch(kv.Key, "^[1-6]$") && value.Length > 0) choices[kv.Key] = value;
                }
                bool hasChoices = !isOx && choices.Count >= 2;

                string text = await AskClaudeAsync(key, sheet, question, hasChoices ? choices : null, isOx).ConfigureAwait(false);
                var reply = new AiReply { HttpOk = true, Ok = true, Model = "claude", Answer = text };
                if (isOx)
                {
                    var ox = Regex.Matches(text.ToUpperInvariant(), "[OX]");
                    if (ox.Count == 0) return Fail("ai-failed");
                    reply.Choice = ox[ox.Count - 1].Value;
                    reply.Answer = reply.Choice;
                }
                else if (hasChoices)
                {
                    var digits = Regex.Matches(text, "[1-6]");
                    string? choice = digits.Count > 0 ? digits[digits.Count - 1].Value : null;
                    if (choice != null && !choices.ContainsKey(choice)) choice = null;
                    // 번호 없이 보기 글로 답했으면 그 보기를 찾는다. 보기와 무관한 문장이면 실패 처리
                    if (choice == null)
                    {
                        var hits = choices.Keys.Where(k => Compact(choices[k]).Length >= 2 && Compact(text).Contains(Compact(choices[k]))).ToList();
                        if (hits.Count == 1) choice = hits[0];
                    }
                    if (choice == null) return Fail("ai-failed");
                    reply.Choice = choice;
                    reply.Answer = $"{choice}. {choices[choice]}";
                }
                return reply;
            }
            catch (Exception e)
            {
                return Fail(ErrorCode(e));
            }
        }

        // ===== Jev (TypeSafe) — 선택 =====
        // 사용자가 TypeSafe 키도 넣었으면 OX·보기 문제는 AI판처럼 Jev가 먼저 답한다 (약 0.2초, 확신 점수 포함, 거의 무료).
        // 서버 ask.js 의 askJev / askJevImage 를 그대로 옮긴 것. 공식 SDK가 없어 HTTP로 부른다.

        private const string JevUrl = "https://api.typesafe.ai/v1/systemone";
        private static readonly HttpClient _jevHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };

        private sealed class JevHttpException : Exception
        {
            public int Status { get; }
            public JevHttpException(int status, string body) : base($"jev {status} {body}") { Status = status; }
        }

        private static string JevErrorCode(Exception e)
        {
            LastError = e.GetType().Name + ": " + e.Message;
            System.Diagnostics.Debug.WriteLine("[AI] " + LastError);
            if (e is JevHttpException http)
                return http.Status == 401 || http.Status == 403 ? "bad-jev-key" : http.Status == 429 ? "rate-limited" : "ai-failed";
            if (e is InvalidOperationException || e is JsonException || e is KeyNotFoundException) return "ai-failed";
            return "network:" + e.GetType().Name;
        }

        private static async Task<JsonDocument> JevPostAsync(string jevKey, object body, bool images)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, JevUrl);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + jevKey);
            if (images) request.Headers.TryAddWithoutValidation("TypeSafe-Danger-Zone-Images", "true");
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await _jevHttp.SendAsync(request).ConfigureAwait(false);
            string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new JevHttpException((int)response.StatusCode, text.Length > 120 ? text.Substring(0, 120) : text);
            return JsonDocument.Parse(text);
        }

        private static readonly Dictionary<string, string> OxCriteria = new()
        {
            ["O"] = "문제의 진술이 사실이다(맞다)",
            ["X"] = "문제의 진술이 사실이 아니다(틀리다)",
        };

        private static double? JevNum(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

        private static async Task<(string choice, double? confidence, double? probability)> AskJevAsync(
            string jevKey, string question, Dictionary<string, string> criteria)
        {
            using var doc = await JevPostAsync(jevKey, new
            {
                model = "jev-latest",
                state = question,
                questions = new { answer = new { type = "choice", instructions = "이 한국어 퀴즈 문제의 정답", criteria } }
            }, images: false).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("answers", out var answers) || !answers.TryGetProperty("answer", out var ans)
                || !ans.TryGetProperty("choice", out var c) || c.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(c.GetString()))
                throw new InvalidOperationException("jev-no-answer");
            string choice = c.GetString()!;
            // probability: 고른 보기의 확률 (보기 문제는 이것으로 확신을 본다)
            double? p = ans.TryGetProperty("probabilities", out var probs) && probs.ValueKind == JsonValueKind.Object ? JevNum(probs, choice) : null;
            return (choice, JevNum(ans, "confidence"), p);
        }

        /// <summary>Jev 키가 살아 있는지 확인 (아주 작은 질문 하나, 요금은 사실상 0). 맞으면 빈 문자열.</summary>
        public static async Task<string> VerifyJevAsync(string jevKey)
        {
            try
            {
                await AskJevAsync(jevKey, "1 더하기 1은 2이다.", OxCriteria).ConfigureAwait(false);
                return string.Empty;
            }
            catch (Exception e)
            {
                return JevErrorCode(e);
            }
        }

        /// <summary>OX·보기 문제를 Jev에게. 보기가 없는 주관식은 Jev가 못 하므로 부르지 말 것.</summary>
        public static async Task<AiReply> AskJevTextAsync(string jevKey, string sheet, AiQuestion q)
        {
            try
            {
                bool isOx = sheet == AiAskService.SheetOx;
                string question = Clean(q.Question, 300);
                if (isOx) question = AiAskService.StripQuizTail(question);
                if (Regex.Replace(question, @"\s", "").Length < 4) return Fail("too-short");

                var choices = new Dictionary<string, string>();
                foreach (var kv in q.Choices.Take(6))
                {
                    string value = Clean(kv.Value, 60);
                    if (Regex.IsMatch(kv.Key, "^[1-6]$") && value.Length > 0) choices[kv.Key] = value;
                }
                var (choice, confidence, probability) = await AskJevAsync(jevKey, question, isOx ? OxCriteria : choices).ConfigureAwait(false);
                return new AiReply
                {
                    HttpOk = true, Ok = true, Model = "jev", Choice = choice,
                    Answer = isOx ? choice : $"{choice}. {(choices.TryGetValue(choice, out var text) ? text : string.Empty)}".Trim(),
                    Confidence = confidence, Probability = probability,
                };
            }
            catch (Exception e)
            {
                return Fail(JevErrorCode(e));
            }
        }

        /// <summary>Jev가 캡처 사진을 보고 보기 번호(O/X)만 고른다. OX·올라올라 전용, 사진은 가로·세로 280px 이상.</summary>
        public static async Task<AiReply> AskJevImageAsync(string jevKey, string sheet, byte[] jpeg)
        {
            try
            {
                bool isOx = sheet == AiAskService.SheetOx;
                string reference = "img-" + Guid.NewGuid();
                object criteria = isOx
                    ? new Dictionary<string, string> { ["O"] = "화면의 진술이 사실이다(맞다)", ["X"] = "화면의 진술이 사실이 아니다(틀리다)" }
                    : new Dictionary<string, string> { ["1"] = "화면의 1번 보기", ["2"] = "화면의 2번 보기", ["3"] = "화면의 3번 보기", ["4"] = "화면의 4번 보기" };
                using var doc = await JevPostAsync(jevKey, new
                {
                    model = "jev-latest",
                    state = new { screen = reference },
                    assets = new Dictionary<string, object> { [reference] = new { type = "image", format = "jpg", data_base64 = Convert.ToBase64String(jpeg) } },
                    questions = new
                    {
                        answer = new
                        {
                            type = "choice",
                            instructions = isOx
                                ? "`screen`은 한국어 OX 퀴즈 게임 화면이다. 화면에 적힌 진술이 맞는가"
                                : "`screen`은 한국어 퀴즈 게임 화면이다. 화면의 문제에 대한 정답 보기 번호",
                            criteria
                        },
                        // 같은 요청에서 "지금 퀴즈 문제 화면인가"도 함께 묻는다 (대기실·정답 발표 화면에서 엉뚱한 답이 뜨지 않게)
                        is_quiz = new
                        {
                            type = "noul",
                            instructions = "`screen`에 지금 풀어야 할 퀴즈 문제가 떠 있는가",
                            criteria = new Dictionary<string, string>
                            {
                                ["true"] = "문제 글(질문이나 OX 진술)이 화면에 보이고 아직 답을 고르는 중이다",
                                ["false"] = "대기실·방 목록·순위·정답 발표·다음 문제 준비·안내 화면이거나 문제 글이 보이지 않는다",
                            }
                        }
                    }
                }, images: true).ConfigureAwait(false);

                var answers = doc.RootElement.GetProperty("answers");
                var ans = answers.GetProperty("answer");
                string choice = ans.GetProperty("choice").GetString() ?? string.Empty;
                if (choice.Length == 0) return Fail("ai-failed");
                double? screen = answers.TryGetProperty("is_quiz", out var quiz) ? JevNum(quiz, "noul") : null;
                // 퀴즈 화면 확률 30% 미만이면 답을 내지 않는다
                if (screen.HasValue && screen.Value < 0.3) return new AiReply { HttpOk = true, Ok = false, Error = "not-quiz", Screen = screen };
                return new AiReply { HttpOk = true, Ok = true, Model = "jev-vision", Choice = choice, Answer = choice, Confidence = JevNum(ans, "confidence"), Screen = screen };
            }
            catch (Exception e)
            {
                return Fail(JevErrorCode(e));
            }
        }

        // ===== 캡처 사진으로 묻기 =====
        // 화면 인식(OCR)이 깨졌을 때: Claude가 사진을 직접 보고 문제·보기를 읽어 답한다

        private static readonly Dictionary<string, JsonElement> VisionSchema = new()
        {
            ["type"] = JsonSerializer.SerializeToElement("object"),
            ["properties"] = JsonSerializer.SerializeToElement(new
            {
                is_quiz = new { type = "boolean" },
                question = new { type = "string" },
                choices = new { type = "array", items = new { type = "string" } },
                answer_number = new { type = "integer" },
                answer_text = new { type = "string" }
            }),
            ["required"] = JsonSerializer.SerializeToElement(new[] { "is_quiz", "question", "choices", "answer_number", "answer_text" }),
            ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        };

        public static async Task<AiReply> AskImageAsync(string key, string sheet, byte[] jpeg)
        {
            try
            {
                bool isOx = sheet == AiAskService.SheetOx;
                string kind = isOx
                    ? "OX 퀴즈다. 진술이 맞으면 answer_text를 \"O\", 틀리면 \"X\"로 하고 answer_number는 0."
                    : sheet == SheetGaro || sheet == SheetKkong
                        ? "주관식 퀴즈다. 정답 낱말 하나만 answer_text에 쓰고(설명·조사 없이) answer_number는 0. 화면에 \"(4글자)\"처럼 글자 수가 있으면 정확히 그 글자 수로."
                        : "보기가 있으면 정답 보기 번호를 answer_number(1부터)에, 그 보기 내용을 answer_text에 써라.";
                // 올라올라 사진은 Sonnet 5.5, OX·주관식 사진은 Haiku 5.5 (서버와 같음)
                bool sonnet = sheet == AiAskService.SheetOlla;

                var request = new MessageCreateParams
                {
                    Model = sonnet ? "claude-sonnet-5-5" : "claude-haiku-5-5",
                    MaxTokens = 3000,
                    OutputConfig = new BetaOutputConfig
                    {
                        Effort = sonnet ? Effort.Low : Effort.Medium,
                        Format = new BetaJsonOutputFormat { Schema = VisionSchema },
                    },
                    System = $"너는 한국어 퀴즈 게임 화면을 보고 정답을 맞히는 도우미다. 화면의 문제와 보기를 그대로 읽어 question·choices에 옮기고 정답을 골라라. {kind} 퀴즈 문제 화면이 아니면(대기실, 정답 발표, 순위 화면 등) is_quiz=false. 문제가 \"아닌 것/않는 것/틀린 것\"을 물으면 조건에 맞지 않는 보기를 골라라. 답은 한국어로.",
                    Messages = new List<BetaMessageParam>
                    {
                        new BetaUserMessageParam
                        {
                            Content = new List<BetaContentBlockParam>
                            {
                                new BetaImageBlockParam { Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(jpeg), MediaType = MediaType.ImageJpeg } },
                                new BetaTextBlockParam { Text = "이 화면의 퀴즈 정답은?" },
                            },
                        },
                    },
                };
                // Haiku는 서버 쪽 이어받기(fallbacks)가 없다 → Sonnet일 때만 붙인다 (null로 보내면 400)
                if (sonnet)
                {
                    request = request with
                    {
                        Betas = new List<Anthropic.Core.ApiEnum<string, Anthropic.Models.Beta.AnthropicBeta>> { FallbackBeta },
                        Fallbacks = new Default(),
                    };
                }

                var response = await Client(key).Beta.Messages.Create(request).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(TextOf(response));
                var v = doc.RootElement;
                if (!v.GetProperty("is_quiz").GetBoolean()) return Fail("not-quiz");

                string readQuestion = v.GetProperty("question").GetString() ?? string.Empty;
                var readChoices = v.GetProperty("choices").EnumerateArray().Select(c => Clean(c.GetString(), 60)).ToList();
                int number = v.GetProperty("answer_number").GetInt32();
                string answerText = v.GetProperty("answer_text").GetString() ?? string.Empty;

                string choiceText = number > 0 && number <= readChoices.Count ? readChoices[number - 1] : string.Empty;
                string answer = number > 0
                    ? $"{number}. {(choiceText.Length > 0 ? choiceText : answerText)}"
                    : FitLength(answerText, AnswerLength(readQuestion));
                // choice: OX는 O/X, 객관식은 보기 번호
                string choice = string.Empty;
                if (isOx)
                {
                    var ox = Regex.Match(answerText.ToUpperInvariant(), "[OX]");
                    if (ox.Success) choice = ox.Value;
                }
                else if (number > 0)
                {
                    choice = number.ToString();
                }

                return new AiReply
                {
                    HttpOk = true,
                    Ok = true,
                    Model = "claude-vision",
                    Question = Clean(readQuestion, 300),
                    Choices = readChoices,
                    Answer = Clean(isOx && choice.Length > 0 ? choice : answer, 80),
                    Choice = choice,
                };
            }
            catch (JsonException)
            {
                return Fail("ai-failed");
            }
            catch (KeyNotFoundException)
            {
                return Fail("ai-failed");
            }
            catch (Exception e)
            {
                return Fail(ErrorCode(e));
            }
        }
    }
}
#endif
