using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace QuizHelper.Services
{
    /// <summary>
    /// 틀린 답을 웹과 같은 공유 서버(/api/report)로 신고한다.
    /// 웹앱의 🚩 신고 버튼과 같은 엔드포인트를 쓴다. 실패해도 앱은 계속 동작한다.
    /// </summary>
    public static class ReportSync
    {
        public static string Endpoint { get; set; } = "https://qplay-search.vercel.app/api/report";

        private static readonly HttpClient _http = CreateHttp();

        private static HttpClient CreateHttp()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("QuizHelper-Desktop");
            return client;
        }

        /// <summary>
        /// 틀린 답 신고. category는 설치형 카테고리(garosero/kkong/ollaolla/ox_xo)이며 서버 이름으로 변환해 보낸다.
        /// 성공하면 true, 실패(네트워크·서버 오류 등)하면 조용히 false.
        /// </summary>
        public static async Task<bool> SendAsync(string category, string question, string answer)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(question) || string.IsNullOrWhiteSpace(answer))
                    return false;

                string cat = CollectSync.SheetNames.TryGetValue(category ?? string.Empty, out var mapped)
                    ? mapped
                    : (category ?? string.Empty);

                var payload = new
                {
                    cat,
                    question = question.Trim(),
                    answer = answer.Trim(),
                    client = CollectSync.ClientId
                };

                string json = JsonSerializer.Serialize(payload);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(Endpoint, content);
                return resp.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }
    }
}
