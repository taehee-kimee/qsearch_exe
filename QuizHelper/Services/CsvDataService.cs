using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FuzzySharp;
using QuizHelper.Models;

namespace QuizHelper.Services
{
    /// <summary>
    /// OCR 화면 타입 분류
    /// </summary>
    public enum ScreenType
    {
        Question,       // 문제 화면 - DB 매칭 필요
        Answer,         // 정답 화면 - 정답 직접 추출
        SystemMessage,  // 시스템 메시지 - 무시
        AntiMacro,      // 매크로 방지 화면 - 무시
        Unknown         // 알 수 없음
    }

    /// <summary>
    /// 화면 분류 결과
    /// </summary>
    public class ScreenClassification
    {
        public ScreenType Type { get; set; }
        public string? ExtractedAnswer { get; set; }  // 정답 화면일 때 추출된 정답
        public int? AnswerLength { get; set; }        // 글자수 힌트 (있는 경우)
        public string CleanedText { get; set; } = string.Empty;  // 전처리된 텍스트
    }

    public class CsvDataService
    {
        private readonly List<QuizEntry> _entries = new();
        private readonly string _dataFolderPath;
        private readonly string _logFilePath;
        
        // 역색인: 키워드 → 항목 인덱스 목록
        private Dictionary<string, HashSet<int>> _keywordIndex = new();

        // IDF 가중치용 문서 빈도
        private Dictionary<string, int> _keywordDocFrequency = new Dictionary<string, int>();

        // 일반적인 조사/어미 등 무의미한 단어
        private static readonly HashSet<string> _commonWords = new HashSet<string>
        {
            "것이다", "입니다", "습니다", "한다", "이다", "있다", "없다",
            "하는", "되는", "있는", "없는", "것은", "것을", "것이",
            "무엇", "어떤", "다음", "중에서", "가운데", "대한",
            "하고", "에서", "으로", "부터", "까지", "라고", "했다", "된다", "하여",
            "같은", "통해", "위해", "중인", "라는", "해서", "하면", "때문",
            "그리고", "또는", "그러나", "하지만", "따라서",
            "문제", "정답", "보기", "해당", "관련", "경우"
        };

        private struct EntryScore
        {
            public int Score;
            public string MatchType;
            public bool SkippedByPreFilter;
        }

        public int QuestionCount => _entries.Count;
        public string? CurrentCategory { get; private set; }
        
        /// <summary>
        /// 로그 파일에 메시지 기록
        /// </summary>
        private void Log(string message)
        {
            try
            {
                var timestamp = DateTime.Now.ToString("HH:mm:ss");
                File.AppendAllText(_logFilePath, $"[{timestamp}] {message}\r\n");
            }
            catch { /* 로그 실패는 무시 */ }
        }
        
        /// <summary>
        /// 로그 파일 초기화 (앱 시작 시)
        /// </summary>
        private void ClearLog()
        {
            try
            {
                if (File.Exists(_logFilePath))
                    File.WriteAllText(_logFilePath, $"=== Quiz Helper 매칭 로그 ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===\r\n\r\n");
            }
            catch { }
        }

        public CsvDataService()
        {
            // Get the data folder path relative to the executable
            string basePath = AppDomain.CurrentDomain.BaseDirectory;
            _dataFolderPath = Path.Combine(basePath, "data");
            _logFilePath = Path.Combine(basePath, "match_log.txt");

            // Also check parent directories for development scenario
            if (!Directory.Exists(_dataFolderPath))
            {
                string? currentDir = basePath;
                for (int i = 0; i < 5; i++)
                {
                    currentDir = Directory.GetParent(currentDir)?.FullName;
                    if (currentDir == null) break;

                    string potentialPath = Path.Combine(currentDir, "data");
                    if (Directory.Exists(potentialPath))
                    {
                        _dataFolderPath = potentialPath;
                        _logFilePath = Path.Combine(currentDir, "match_log.txt");
                        break;
                    }
                }
            }
            
            // 로그 파일 초기화
            ClearLog();
        }

        /// <summary>
        /// Get list of available CSV categories (file names without extension)
        /// Only includes CSV files in the root data folder (excludes subfolders like backup)
        /// </summary>
        public List<string> GetAvailableCategories()
        {
            var categories = new List<string>();

            if (!Directory.Exists(_dataFolderPath))
                return categories;

            // TopDirectoryOnly: backup 등 하위 폴더 제외
            var csvFiles = Directory.GetFiles(_dataFolderPath, "*.csv", SearchOption.TopDirectoryOnly);
            foreach (var file in csvFiles)
            {
                categories.Add(Path.GetFileNameWithoutExtension(file));
            }

            return categories;
        }

        /// <summary>
        /// Load a specific CSV file by category name
        /// </summary>
        public async Task<int> LoadCategoryAsync(string categoryName)
        {
            _entries.Clear();
            CurrentCategory = categoryName;

            if (!Directory.Exists(_dataFolderPath))
            {
                Directory.CreateDirectory(_dataFolderPath);
                return 0;
            }

            // 웹에서 받아 둔 최신 족보가 있으면 그걸, 없으면 앱에 들어 있는 족보를 쓴다
            string filePath = ResolveCategoryPath(categoryName, out bool fromWeb);
            DataSource = fromWeb ? "web" : "bundled";
            if (File.Exists(filePath))
            {
                await LoadCsvFileAsync(filePath);
            }
            Log($"[DATA] {categoryName}: {(fromWeb ? "웹 최신 족보" : "앱 기본 족보")} 사용, {_entries.Count}개");

            // 직접 수집한 문제 (앱 업데이트와 무관한 사용자 폴더에 저장됨)
            while (_pendingAdds.TryDequeue(out _)) { } // 파일에 이미 들어 있으므로 대기열은 비움
            string collectedPath = GetCollectedFilePath(categoryName);
            int beforeCollected = _entries.Count;
            if (File.Exists(collectedPath))
            {
                await LoadCsvFileAsync(collectedPath);
            }
            CollectedCount = _entries.Count - beforeCollected;

            // 역색인 빌드
            BuildKeywordIndex();

            return _entries.Count;
        }

        // ===== 웹 최신 족보 =====
        // 족보는 매일 밤 수집 문제가 합쳐져 웹 사이트에 올라간다. 설치형도 릴리스 없이 그걸 받아 쓴다.

        /// <summary>웹 족보 파일 주소 (카테고리 이름.csv 가 붙는다)</summary>
        public static string WebDataBaseUrl { get; set; } = "https://taehee-kimee.github.io/qplay_search/categories/";

        /// <summary>받아 둔 웹 족보 보관 폴더 (%APPDATA%\QuizHelper\data_cache) — 앱 업데이트와 무관</summary>
        public static string DataCacheFolder { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuizHelper", "data_cache");

        /// <summary>현재 카테고리를 어디서 읽었는지 ("web" / "bundled")</summary>
        public string DataSource { get; private set; } = "bundled";

        private static readonly System.Net.Http.HttpClient _http = CreateHttpClient();

        private static System.Net.Http.HttpClient CreateHttpClient()
        {
            var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("QuizHelper-Desktop");
            return client;
        }

        private string BundledPath(string categoryName) => Path.Combine(_dataFolderPath, $"{categoryName}.csv");
        private static string CachePath(string categoryName) => Path.Combine(DataCacheFolder, $"{categoryName}.csv");

        private string ResolveCategoryPath(string categoryName, out bool fromWeb)
        {
            string cached = CachePath(categoryName);
            string bundled = BundledPath(categoryName);
            fromWeb = File.Exists(cached) && LooksComplete(CountDataLines(File.ReadAllText(cached, Encoding.UTF8)), bundled);
            return fromWeb ? cached : bundled;
        }

        private static int CountDataLines(string text)
        {
            int count = 0;
            foreach (var line in text.Split('\n'))
            {
                if (line.Contains('\t') || line.Contains('?')) count++;
            }
            return count;
        }

        /// <summary>받은 파일이 잘리거나 엉뚱한 내용이 아닌지: 앱 기본 족보의 90% 이상이어야 쓴다</summary>
        private static bool LooksComplete(int lines, string bundledPath)
        {
            if (lines < 100) return false;
            if (!File.Exists(bundledPath)) return true;
            int bundledLines = CountDataLines(File.ReadAllText(bundledPath, Encoding.UTF8));
            return lines >= bundledLines * 0.9;
        }

        /// <summary>
        /// 웹에서 최신 족보를 받아 보관 폴더에 저장. 바뀐 내용이 있으면 true (그 카테고리를 다시 불러오면 반영됨).
        /// 인터넷이 안 되거나 받은 파일이 이상하면 아무것도 바꾸지 않고 false.
        /// </summary>
        public async Task<bool> RefreshCategoryFromWebAsync(string categoryName)
        {
            try
            {
                Directory.CreateDirectory(DataCacheFolder);
                string cached = CachePath(categoryName);
                string etagPath = cached + ".etag";

                using var request = new System.Net.Http.HttpRequestMessage(
                    System.Net.Http.HttpMethod.Get, WebDataBaseUrl + Uri.EscapeDataString(categoryName) + ".csv");
                if (File.Exists(cached) && File.Exists(etagPath))
                {
                    string etag = File.ReadAllText(etagPath).Trim();
                    if (etag.Length > 0)
                        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                }

                using var response = await _http.SendAsync(request);
                if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
                {
                    Log($"[DATA] {categoryName}: 웹 족보 변경 없음");
                    return false;
                }
                if (!response.IsSuccessStatusCode)
                {
                    Log($"[DATA] {categoryName}: 웹 족보 받기 실패 ({(int)response.StatusCode})");
                    return false;
                }

                byte[] bytes = await response.Content.ReadAsByteArrayAsync();
                string text = Encoding.UTF8.GetString(bytes);
                if (!LooksComplete(CountDataLines(text), BundledPath(categoryName)))
                {
                    Log($"[DATA] {categoryName}: 받은 족보가 너무 짧아 무시");
                    return false;
                }

                if (File.Exists(cached) && File.ReadAllBytes(cached).AsSpan().SequenceEqual(bytes))
                {
                    SaveEtag(etagPath, response);
                    return false;
                }

                string temp = cached + ".tmp";
                await File.WriteAllBytesAsync(temp, bytes);
                File.Move(temp, cached, overwrite: true);
                SaveEtag(etagPath, response);
                Log($"[DATA] {categoryName}: 웹 최신 족보 받음 ({CountDataLines(text)}줄)");
                return true;
            }
            catch (Exception ex)
            {
                Log($"[DATA] {categoryName}: 웹 족보 받기 오류 ({ex.Message})");
                return false;
            }
        }

        private static void SaveEtag(string etagPath, System.Net.Http.HttpResponseMessage response)
        {
            try
            {
                var etag = response.Headers.ETag?.Tag;
                if (!string.IsNullOrEmpty(etag)) File.WriteAllText(etagPath, etag);
            }
            catch { /* ETag 저장 실패는 다음에 다시 받으면 그만 */ }
        }

        // ===== 수집 문제 지원 =====

        /// <summary>수집한 문제를 저장하는 폴더 (%APPDATA%\QuizHelper\collected)</summary>
        public static string CollectedFolderPath { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuizHelper", "collected");

        public static string GetCollectedFilePath(string category) =>
            Path.Combine(CollectedFolderPath, $"{category}.csv");

        /// <summary>현재 카테고리에 들어 있는 수집 문제 수</summary>
        public int CollectedCount { get; private set; }

        // 검색 중(배경 스레드 포함)에는 _entries를 바꾸지 않도록 보호
        private readonly System.Threading.ReaderWriterLockSlim _searchLock =
            new(System.Threading.LockRecursionPolicy.SupportsRecursion);
        private readonly System.Collections.Concurrent.ConcurrentQueue<QuizEntry> _pendingAdds = new();

        public MatchResult? FindBestMatch(string ocrText, int minimumScore = 80)
        {
            FlushPendingAdds();
            _searchLock.EnterReadLock();
            try { return FindBestMatchCore(ocrText, minimumScore); }
            finally { _searchLock.ExitReadLock(); }
        }

        public SearchResults FindTopMatches(string ocrText, int minimumScore = 80, int maxCount = 3)
        {
            _searchLock.EnterReadLock();
            try { return FindTopMatchesCore(ocrText, minimumScore, maxCount); }
            finally { _searchLock.ExitReadLock(); }
        }

        /// <summary>
        /// 이미 같은 문제·답 쌍이 있는지 (현재 카테고리 + 대기열)
        /// </summary>
        public bool ContainsPair(string question, string answer)
        {
            string q = NormalizeText(question).Replace(" ", "");
            var answerKeys = new HashSet<string>(GetAnswerKeys(answer));
            bool Same(QuizEntry e) =>
                NormalizeText(e.Question).Replace(" ", "") == q &&
                GetAnswerKeys(e.Answer).Any(answerKeys.Contains);

            if (_pendingAdds.Any(Same)) return true;

            _searchLock.EnterReadLock();
            try { return _entries.Any(Same); }
            finally { _searchLock.ExitReadLock(); }
        }

        /// <summary>
        /// 수집한 문제를 검색 대상에 추가 (다음 검색 때 반영)
        /// </summary>
        public void QueueCollectedEntry(QuizEntry entry)
        {
            if (!string.Equals(entry.Category, CurrentCategory, StringComparison.OrdinalIgnoreCase))
                return;
            _pendingAdds.Enqueue(entry);
            CollectedCount++;
        }

        /// <summary>
        /// 대기 중인 수집 문제를 _entries와 역색인에 반영. 다른 검색이 돌고 있으면 다음 기회로 미룬다.
        /// </summary>
        private void FlushPendingAdds()
        {
            if (_pendingAdds.IsEmpty) return;
            if (!_searchLock.TryEnterWriteLock(0)) return;
            try
            {
                while (_pendingAdds.TryDequeue(out var entry))
                {
                    int idx = _entries.Count;
                    _entries.Add(entry);
                    foreach (var keyword in ExtractIndexKeywords(entry.Question).Concat(ExtractIndexKeywords(entry.Answer)))
                    {
                        if (!_keywordIndex.TryGetValue(keyword, out var set))
                            _keywordIndex[keyword] = set = new HashSet<int>();
                        if (set.Add(idx))
                            _keywordDocFrequency[keyword] = set.Count;
                    }
                    Log($"[COLLECT] 검색 대상에 추가: {TruncateForLog(entry.Question, 40)} -> {entry.Answer}");
                }
            }
            finally { _searchLock.ExitWriteLock(); }
        }

        public async Task<int> LoadAllCsvFilesAsync()
        {
            _entries.Clear();
            CurrentCategory = null;

            if (!Directory.Exists(_dataFolderPath))
            {
                Directory.CreateDirectory(_dataFolderPath);
                return 0;
            }

            var csvFiles = Directory.GetFiles(_dataFolderPath, "*.csv", SearchOption.AllDirectories);

            foreach (var file in csvFiles)
            {
                await LoadCsvFileAsync(file);
            }

            // 역색인 빌드
            BuildKeywordIndex();
            
            return _entries.Count;
        }

        private async Task LoadCsvFileAsync(string filePath)
        {
            try
            {
                // Get category from filename
                string category = Path.GetFileNameWithoutExtension(filePath);

                // Read with UTF-8 encoding (for Korean text)
                var lines = await File.ReadAllLinesAsync(filePath, Encoding.UTF8);

                bool isFirstLine = true;
                foreach (var line in lines)
                {
                    // Skip header row
                    if (isFirstLine)
                    {
                        isFirstLine = false;
                        // Check if this looks like a header
                        if (line.Contains("question", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("answer", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("질문", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("답", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    var parts = ParseCsvLine(line);
                    if (parts.Length >= 2)
                    {
                        _entries.Add(new QuizEntry
                        {
                            Question = parts[0].Trim(),
                            Answer = parts[1].Trim(),
                            Category = category
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading CSV {filePath}: {ex.Message}");
            }
        }

        /// <summary>
        /// 역색인 빌드 - 각 질문의 키워드를 인덱싱
        /// </summary>
        private void BuildKeywordIndex()
        {
            _keywordIndex.Clear();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                // 질문과 답에서 키워드 추출
                var keywords = ExtractIndexKeywords(entry.Question);
                var answerKeywords = ExtractIndexKeywords(entry.Answer);
                
                foreach (var keyword in keywords.Concat(answerKeywords))
                {
                    if (!_keywordIndex.ContainsKey(keyword))
                    {
                        _keywordIndex[keyword] = new HashSet<int>();
                    }
                    _keywordIndex[keyword].Add(i);
                }
            }
            
            // Build document frequency
            _keywordDocFrequency.Clear();
            foreach (var kvp in _keywordIndex)
            {
                _keywordDocFrequency[kvp.Key] = kvp.Value.Count;
            }

            sw.Stop();
            Log($"[INDEX] 역색인 빌드 완료: {_keywordIndex.Count}개 키워드, {_entries.Count}개 항목, {sw.ElapsedMilliseconds}ms");
        }

        // 끝에서 떼어낼 1글자 조사
        private static readonly HashSet<char> _josaSuffixes1 = new HashSet<char>
        {
            '가', '이', '은', '는', '을', '를', '의', '에', '도', '로'
        };

        // 끝에서 떼어낼 2글자 조사/어미
        private static readonly string[] _josaSuffixes2 =
        {
            "에서", "으로", "부터", "까지", "에게", "라고", "처럼", "보다"
        };

        /// <summary>
        /// 인덱싱용 키워드 추출 (2글자 이상 한글 단어 + 조사 stripping 변형)
        /// </summary>
        private static HashSet<string> ExtractIndexKeywords(string text)
        {
            var keywords = new HashSet<string>();
            if (string.IsNullOrEmpty(text)) return keywords;

            // 정규화
            string normalized = text.ToLowerInvariant();

            // 한글 단어 추출 (2글자 이상)
            var matches = System.Text.RegularExpressions.Regex.Matches(normalized, @"[가-힣]{2,}");
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                string word = match.Value;
                if (IsCommonWord(word)) continue;

                keywords.Add(word);

                // 조사 stripping 변형 추가
                // - "버즈가" → "버즈", "싱글앨범의" → "싱글앨범", "타이틀곡은" → "타이틀곡"
                // - 변형이 2글자 이상이고 일반어가 아닐 때만 추가
                string? variant = StripJosaSuffix(word);
                if (variant != null && !IsCommonWord(variant))
                {
                    keywords.Add(variant);
                }
            }

            // 영문 단어 추출 (2글자 이상)
            var engMatches = System.Text.RegularExpressions.Regex.Matches(normalized, @"[a-z]{2,}");
            foreach (System.Text.RegularExpressions.Match match in engMatches)
            {
                keywords.Add(match.Value);
            }

            // 숫자 추출 (연도 등)
            var numMatches = System.Text.RegularExpressions.Regex.Matches(text, @"\d{2,}");
            foreach (System.Text.RegularExpressions.Match match in numMatches)
            {
                keywords.Add(match.Value);
            }

            return keywords;
        }

        /// <summary>
        /// 끝의 조사를 떼어낸 변형을 반환. 2글자 미만이면 null.
        /// 2글자 조사를 우선 시도하고, 안 맞으면 1글자 조사 시도.
        /// </summary>
        private static string? StripJosaSuffix(string word)
        {
            // 2글자 조사 (단어 길이 4 이상이어야 변형이 2글자 이상 남음)
            if (word.Length >= 4)
            {
                foreach (var suffix in _josaSuffixes2)
                {
                    if (word.EndsWith(suffix))
                    {
                        return word.Substring(0, word.Length - 2);
                    }
                }
            }

            // 1글자 조사 (단어 길이 3 이상이어야 변형이 2글자 이상 남음)
            if (word.Length >= 3 && _josaSuffixes1.Contains(word[word.Length - 1]))
            {
                return word.Substring(0, word.Length - 1);
            }

            return null;
        }

        /// <summary>
        /// 역색인을 사용해 후보 인덱스 추출
        /// </summary>
        private HashSet<int> GetCandidatesByKeywords(string ocrText, int maxCandidates = 100)
        {
            var candidates = new HashSet<int>();
            var ocrKeywords = ExtractIndexKeywords(ocrText);
            
            if (ocrKeywords.Count == 0)
                return candidates;
            
            // 각 키워드에 해당하는 항목 수집
            var keywordHits = new Dictionary<int, double>(); // 항목 인덱스 → IDF 가중 점수

            int totalEntries = _entries.Count > 0 ? _entries.Count : 1;

            foreach (var keyword in ocrKeywords)
            {
                if (_keywordIndex.TryGetValue(keyword, out var indices))
                {
                    // IDF 가중치: 희귀한 키워드일수록 높은 점수
                    double idfWeight = _keywordDocFrequency.ContainsKey(keyword)
                        ? (double)totalEntries / _keywordDocFrequency[keyword]
                        : 1.0;

                    foreach (var idx in indices)
                    {
                        if (!keywordHits.ContainsKey(idx))
                            keywordHits[idx] = 0;
                        keywordHits[idx] += idfWeight;
                    }
                }
            }
            
            // 키워드 매칭 수가 많은 순으로 정렬하여 상위 N개 선택
            var sorted = keywordHits
                .OrderByDescending(kv => kv.Value)
                .Take(maxCandidates)
                .Select(kv => kv.Key);
            
            foreach (var idx in sorted)
            {
                candidates.Add(idx);
            }
            
            return candidates;
        }

        /// <summary>
        /// Parse a CSV line using TAB as delimiter.
        /// All CSV files should be normalized using the normalize_csv.ps1 script.
        /// </summary>
        private static string[] ParseCsvLine(string line)
        {
            // Use TAB as the primary delimiter (normalized format)
            if (line.Contains('\t'))
            {
                return line.Split('\t');
            }
            
            // Fallback: Try to split by last '?' followed by space (for non-normalized data)
            int lastQuestionMark = line.LastIndexOf('?');
            if (lastQuestionMark > 0 && lastQuestionMark < line.Length - 2)
            {
                string question = line.Substring(0, lastQuestionMark + 1).Trim();
                string answer = line.Substring(lastQuestionMark + 1).Trim();
                if (!string.IsNullOrEmpty(answer))
                {
                    return new[] { question, answer };
                }
            }
            
            // If no valid split found, return the whole line as a single element
            return new[] { line };
        }

        private MatchResult? FindBestMatchCore(string ocrText, int minimumScore = 80)
        {
            if (string.IsNullOrWhiteSpace(ocrText) || _entries.Count == 0)
                return null;

            // === 1단계: 화면 분류 및 전처리 ===
            var classification = ClassifyScreen(ocrText);

            Log("");
            Log("=== OCR 매칭 시작 ===");
            Log($"원본 OCR: {ocrText.Replace("\r\n", " ").Replace("\n", " ")}");
            Log($"화면 타입: {classification.Type}");

            // 시스템 메시지나 매크로 방지 화면은 무시
            if (classification.Type == ScreenType.SystemMessage)
            {
                Log("[SKIP] 시스템 메시지 - 매칭 불필요");
                return null;
            }

            if (classification.Type == ScreenType.AntiMacro)
            {
                Log("[SKIP] 매크로 방지 화면 - 매칭 불가");
                return null;
            }

            // 정답 화면인 경우: 정답 직접 반환 (DB에서 역조회)
            if (classification.Type == ScreenType.Answer && !string.IsNullOrEmpty(classification.ExtractedAnswer))
            {
                Log($"[ANSWER] 정답 화면 감지 - 추출된 정답: {classification.ExtractedAnswer}");

                // DB에서 해당 정답을 가진 질문 찾기 (학습/확인 용도)
                var matchedEntry = _entries.Find(e =>
                    NormalizeText(e.Answer).Equals(NormalizeText(classification.ExtractedAnswer), StringComparison.OrdinalIgnoreCase));

                return new MatchResult
                {
                    Question = matchedEntry?.Question ?? "(정답 화면에서 추출)",
                    Answer = classification.ExtractedAnswer,
                    Category = matchedEntry?.Category ?? "answer_screen",
                    Score = 100
                };
            }

            // === 2단계: 문제 화면 처리 ===
            // 전처리된 텍스트 사용 (포맷 텍스트 제거됨)
            string cleanedText = !string.IsNullOrEmpty(classification.CleanedText)
                ? classification.CleanedText
                : ocrText;

            string normalizedOcr = NormalizeText(cleanedText);
            int? answerLengthHint = classification.AnswerLength;

            Log($"전처리된 텍스트: {cleanedText}");
            Log($"정규화된 OCR: {normalizedOcr}");

            // === 최소 길이 체크 ===
            // 정규화 후 10글자 미만이면 오매칭 가능성 높음 (예: 외계어 ":뇨't>l" → "뇨 t l")
            const int MinimumOcrLength = 10;
            if (normalizedOcr.Length < MinimumOcrLength)
            {
                Log($"[SKIP] OCR 텍스트가 너무 짧음 ({normalizedOcr.Length}글자 < {MinimumOcrLength}글자)");
                return null;
            }
            if (answerLengthHint.HasValue)
            {
                Log($"글자수 힌트: {answerLengthHint}글자");
            }

            // Extract choices (1.xxx 2.xxx 3.xxx 4.xxx) from OCR text
            var choices = ExtractChoices(ocrText);
            if (choices.Count > 0)
            {
                Log($"추출된 보기: {string.Join(" | ", choices)}");
            }

            // === 3단계: 매칭 후보 검색 (역색인 활용) ===
            // Store top candidates for debugging (QLen for tie-breaking)
            var topCandidates = new List<(string Question, string Answer, int Score, string MatchType, int QLen, string Category)>();
            
            // 성능 측정 시작
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int checkedCount = 0;
            int skippedByPreFilter = 0;
            
            // 키워드는 루프 밖에서 한 번만 추출 (성능 최적화)
            var keywords = ExtractKeywords(normalizedOcr);
            
            // === 역색인으로 후보 추출 ===
            var candidateIndices = GetCandidatesByKeywords(ocrText, 200);
            bool useIndex = candidateIndices.Count > 0;

            if (useIndex)
            {
                Log($"[INDEX] 역색인 후보: {candidateIndices.Count}개");
            }
            else
            {
                Log($"[INDEX] 역색인 후보 없음, 전체 검색");
            }

            // 역색인 후보가 있으면 후보만, 없으면 전체 검색
            var searchTargets = useIndex
                ? candidateIndices.Select(i => (Index: i, Entry: _entries[i]))
                : _entries.Select((e, i) => (Index: i, Entry: e));

            foreach (var (entryIndex, entry) in searchTargets)
            {
                // 글자수 힌트가 있으면 정답 길이로 필터링 (성능 및 정확도 향상)
                if (answerLengthHint.HasValue)
                {
                    int answerLen = entry.Answer.Replace(" ", "").Length;
                    // 허용 오차: ±1 글자 (OCR 오인식 고려)
                    if (Math.Abs(answerLen - answerLengthHint.Value) > 1)
                        continue;
                }

                string normalizedQuestion = NormalizeText(entry.Question);
                string normalizedAnswer = NormalizeText(entry.Answer);

                var score = ScoreEntry(normalizedOcr, normalizedQuestion, normalizedAnswer, keywords, choices, entry.Answer);

                if (score.SkippedByPreFilter)
                {
                    skippedByPreFilter++;
                    continue;
                }
                checkedCount++;

                int finalScore = score.Score;
                string matchType = score.MatchType;

                // === 최적화 2: Early Termination ===
                if (finalScore >= 100)
                {
                    sw.Stop();
                    Log($"[PERF] 매칭 시간: {sw.ElapsedMilliseconds}ms (Early Exit), 검사: {checkedCount}/{_entries.Count}, 스킵: {skippedByPreFilter}");
                    Log($"[EARLY_EXIT] 완전 매칭 발견: {finalScore}% ({matchType})");
                    Log($"  Q: {TruncateForLog(entry.Question, 50)} -> A: {entry.Answer}");

                    return new MatchResult
                    {
                        Question = entry.Question,
                        Answer = entry.Answer,
                        Category = entry.Category,
                        Score = finalScore
                    };
                }

                // === 최적화 3: Top-10 후보만 유지 ===
                if (finalScore >= 50)
                {
                    if (topCandidates.Count < 10)
                    {
                        topCandidates.Add((entry.Question, entry.Answer, finalScore, matchType, normalizedQuestion.Length, entry.Category));
                    }
                    else
                    {
                        int minIdx = 0;
                        int minScore = topCandidates[0].Score;
                        for (int i = 1; i < topCandidates.Count; i++)
                        {
                            if (topCandidates[i].Score < minScore)
                            {
                                minScore = topCandidates[i].Score;
                                minIdx = i;
                            }
                        }
                        if (finalScore > minScore)
                        {
                            topCandidates[minIdx] = (entry.Question, entry.Answer, finalScore, matchType, normalizedQuestion.Length, entry.Category);
                        }
                    }
                }
            }

            // Fallback: 역색인 결과가 부족하면 나머지 항목도 검색
            if (useIndex && (topCandidates.Count == 0 || topCandidates[0].Score < 70))
            {
                Log("[FALLBACK] 역색인 결과 부족, 나머지 항목 검색");
                var fallbackTargets = _entries.Select((e, i) => (Index: i, Entry: e))
                    .Where(x => !candidateIndices.Contains(x.Index));

                foreach (var (entryIndex, entry) in fallbackTargets)
                {
                    if (answerLengthHint.HasValue)
                    {
                        int answerLen = entry.Answer.Replace(" ", "").Length;
                        if (Math.Abs(answerLen - answerLengthHint.Value) > 1)
                            continue;
                    }

                    string normalizedQuestion = NormalizeText(entry.Question);
                    string normalizedAnswer = NormalizeText(entry.Answer);

                    var score = ScoreEntry(normalizedOcr, normalizedQuestion, normalizedAnswer, keywords, choices, entry.Answer);

                    if (score.SkippedByPreFilter)
                    {
                        skippedByPreFilter++;
                        continue;
                    }
                    checkedCount++;

                    int finalScore = score.Score;
                    string matchType = score.MatchType;

                    if (finalScore >= 100)
                    {
                        sw.Stop();
                        Log($"[PERF] 매칭 시간: {sw.ElapsedMilliseconds}ms (Fallback Early Exit), 검사: {checkedCount}/{_entries.Count}, 스킵: {skippedByPreFilter}");
                        Log($"[EARLY_EXIT] 완전 매칭 발견 (fallback): {finalScore}% ({matchType})");
                        Log($"  Q: {TruncateForLog(entry.Question, 50)} -> A: {entry.Answer}");

                        return new MatchResult
                        {
                            Question = entry.Question,
                            Answer = entry.Answer,
                            Category = entry.Category,
                            Score = finalScore
                        };
                    }

                    if (finalScore >= 50)
                    {
                        if (topCandidates.Count < 10)
                        {
                            topCandidates.Add((entry.Question, entry.Answer, finalScore, matchType, normalizedQuestion.Length, entry.Category));
                        }
                        else
                        {
                            int minIdx = 0;
                            int minScore = topCandidates[0].Score;
                            for (int i = 1; i < topCandidates.Count; i++)
                            {
                                if (topCandidates[i].Score < minScore)
                                {
                                    minScore = topCandidates[i].Score;
                                    minIdx = i;
                                }
                            }
                            if (finalScore > minScore)
                            {
                                topCandidates[minIdx] = (entry.Question, entry.Answer, finalScore, matchType, normalizedQuestion.Length, entry.Category);
                            }
                        }
                    }
                }
            }

            // 성능 측정 종료
            sw.Stop();
            string indexStatus = useIndex ? $"역색인({candidateIndices.Count})" : "전체검색";
            Log($"[PERF] 매칭 시간: {sw.ElapsedMilliseconds}ms, {indexStatus}, 검사: {checkedCount}/{_entries.Count}, 스킵: {skippedByPreFilter}");
            
            // Sort by score descending, then by question length similarity to OCR (closer = better)
            int ocrLength = normalizedOcr.Length;
            topCandidates.Sort((a, b) => 
            {
                int scoreCompare = b.Score.CompareTo(a.Score);
                if (scoreCompare != 0) return scoreCompare;
                
                // 동점인 경우: OCR 길이와 가까운 질문을 우선 (더 구체적인 매칭)
                int aDiff = Math.Abs(a.QLen - ocrLength);
                int bDiff = Math.Abs(b.QLen - ocrLength);
                return aDiff.CompareTo(bDiff);
            });
            
            // Log top 3 candidates
            Log($"상위 매칭 후보 (최소 점수: {minimumScore}):");
            for (int i = 0; i < Math.Min(3, topCandidates.Count); i++)
            {
                var candidate = topCandidates[i];
                Log($"  {i + 1}. [{candidate.Score}%][{candidate.MatchType}] Q: {TruncateForLog(candidate.Question, 40)} -> A: {candidate.Answer}");
            }
            
            // === 4단계: 최종 판단 ===
            // 방안 2: 점수 차이 기반 판단
            // - 기준 점수(80%) 이상이면 반환
            // - 또는 1위 >= 65% AND 1위-2위 차이 >= 15점이면 반환
            if (topCandidates.Count > 0)
            {
                var best = topCandidates[0];
                int secondScore = topCandidates.Count > 1 ? topCandidates[1].Score : 0;
                int scoreDiff = best.Score - secondScore;

                bool meetsMinimum = best.Score >= minimumScore;
                bool hasSignificantLead = best.Score >= 65 && scoreDiff >= 15;

                if (meetsMinimum || hasSignificantLead)
                {
                    string reason = meetsMinimum ? $"{best.Score}% >= {minimumScore}%"
                                                  : $"{best.Score}% (차이 {scoreDiff}점)";
                    Log($"[SUCCESS] 매칭 성공: {reason} ({best.MatchType})");

                    return new MatchResult
                    {
                        Question = best.Question,
                        Answer = best.Answer,
                        Category = best.Category,
                        Score = best.Score
                    };
                }

                Log($"[FAIL] 매칭 실패: 최고 점수 {best.Score}% (차이 {scoreDiff}점) - 기준 미달");
            }
            else
            {
                Log("[FAIL] 매칭 실패: 후보 없음");
            }

            // 문제 본문이 가려진(검은 줄 등) 경우: 보기만으로 역추적
            var choiceFallback = FindByChoicesFallback(cleanedText, choices, answerLengthHint);
            if (choiceFallback.Count > 0)
                return choiceFallback[0];

            return null;
        }

        /// <summary>
        /// OCR 텍스트에서 상위 N개 매칭 결과를 반환
        /// </summary>
        private SearchResults FindTopMatchesCore(string ocrText, int minimumScore = 80, int maxCount = 3)
        {
            var results = new SearchResults();

            if (string.IsNullOrWhiteSpace(ocrText) || _entries.Count == 0)
                return results;

            // === 1단계: 화면 분류 및 전처리 ===
            var classification = ClassifyScreen(ocrText);

            Log("");
            Log("=== OCR 매칭 시작 (Top N) ===");
            Log($"원본 OCR: {ocrText.Replace("\r\n", " ").Replace("\n", " ")}");
            Log($"화면 타입: {classification.Type}");

            // 시스템 메시지나 매크로 방지 화면은 무시
            if (classification.Type == ScreenType.SystemMessage)
            {
                Log("[SKIP] 시스템 메시지 - 매칭 불필요");
                return results;
            }

            if (classification.Type == ScreenType.AntiMacro)
            {
                Log("[SKIP] 매크로 방지 화면 - 매칭 불가");
                return results;
            }

            // 정답 화면인 경우: 정답 직접 반환
            if (classification.Type == ScreenType.Answer && !string.IsNullOrEmpty(classification.ExtractedAnswer))
            {
                Log($"[ANSWER] 정답 화면 감지 - 추출된 정답: {classification.ExtractedAnswer}");

                var matchedEntry = _entries.Find(e =>
                    NormalizeText(e.Answer).Equals(NormalizeText(classification.ExtractedAnswer), StringComparison.OrdinalIgnoreCase));

                results.Candidates.Add(new MatchResult
                {
                    Question = matchedEntry?.Question ?? "(정답 화면에서 추출)",
                    Answer = classification.ExtractedAnswer,
                    Category = matchedEntry?.Category ?? "answer_screen",
                    Score = 100,
                    Rank = 1
                });
                return results;
            }

            // === 2단계: 문제 화면 처리 ===
            string cleanedText = !string.IsNullOrEmpty(classification.CleanedText)
                ? classification.CleanedText
                : ocrText;

            string normalizedOcr = NormalizeText(cleanedText);
            int? answerLengthHint = classification.AnswerLength;

            Log($"전처리된 텍스트: {cleanedText}");
            Log($"정규화된 OCR: {normalizedOcr}");

            // === 최소 길이 체크 ===
            const int MinimumOcrLength = 10;
            if (normalizedOcr.Length < MinimumOcrLength)
            {
                Log($"[SKIP] OCR 텍스트가 너무 짧음 ({normalizedOcr.Length}글자 < {MinimumOcrLength}글자)");
                return results;
            }

            // === 3단계: 매칭 (역색인 활용, 하이브리드 모드) ===
            var choices = ExtractChoices(ocrText);
            if (choices.Count > 0)
            {
                Log($"추출된 보기: {string.Join(" | ", choices)}");
            }

            var topCandidates = new List<(string Question, string Answer, int Score, string MatchType, int QLen, string Category)>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int checkedCount = 0;
            int skippedByPreFilter = 0;
            var keywords = ExtractKeywords(normalizedOcr);
            
            bool perfectMatchFound = false;
            int remainingAfterPerfect = 500;
            
            // === 역색인으로 후보 추출 ===
            var candidateIndices = GetCandidatesByKeywords(ocrText, 200);
            bool useIndex = candidateIndices.Count > 0;

            if (useIndex)
            {
                Log($"[INDEX] 역색인 후보: {candidateIndices.Count}개");
            }
            else
            {
                Log($"[INDEX] 역색인 후보 없음, 전체 검색");
            }

            var searchTargets = useIndex
                ? candidateIndices.Select(i => (Index: i, Entry: _entries[i]))
                : _entries.Select((e, i) => (Index: i, Entry: e));

            foreach (var (entryIndex, entry) in searchTargets)
            {
                if (answerLengthHint.HasValue)
                {
                    int answerLen = entry.Answer.Replace(" ", "").Length;
                    if (Math.Abs(answerLen - answerLengthHint.Value) > 1)
                        continue;
                }

                string normalizedQuestion = NormalizeText(entry.Question);
                string normalizedAnswer = NormalizeText(entry.Answer);

                var score = ScoreEntry(normalizedOcr, normalizedQuestion, normalizedAnswer, keywords, choices, entry.Answer);

                if (score.SkippedByPreFilter)
                {
                    skippedByPreFilter++;
                    continue;
                }
                checkedCount++;

                int finalScore = score.Score;
                string matchType = score.MatchType;

                // 100% 매칭 발견 시 하이브리드 모드 시작
                if (finalScore >= 100 && !perfectMatchFound)
                {
                    perfectMatchFound = true;
                    Log($"[HYBRID] 완전 매칭 발견, 추가 {remainingAfterPerfect}개 검색 시작");
                }

                if (finalScore >= 50)
                {
                    if (topCandidates.Count < 10)
                    {
                        topCandidates.Add((entry.Question, entry.Answer, finalScore, matchType, normalizedQuestion.Length, entry.Category));
                    }
                    else
                    {
                        int minIdx = 0;
                        int minScore = topCandidates[0].Score;
                        for (int i = 1; i < topCandidates.Count; i++)
                        {
                            if (topCandidates[i].Score < minScore)
                            {
                                minScore = topCandidates[i].Score;
                                minIdx = i;
                            }
                        }
                        if (finalScore > minScore)
                        {
                            topCandidates[minIdx] = (entry.Question, entry.Answer, finalScore, matchType, normalizedQuestion.Length, entry.Category);
                        }
                    }
                }

                if (perfectMatchFound && --remainingAfterPerfect <= 0)
                {
                    Log($"[HYBRID] 추가 검색 완료, 루프 종료");
                    break;
                }
            }

            // Fallback: 역색인 결과가 부족하면 나머지 항목도 검색
            if (useIndex && (topCandidates.Count == 0 || topCandidates[0].Score < 70))
            {
                Log("[FALLBACK] 역색인 결과 부족, 나머지 항목 검색");
                var fallbackTargets = _entries.Select((e, i) => (Index: i, Entry: e))
                    .Where(x => !candidateIndices.Contains(x.Index));

                foreach (var (entryIndex, entry) in fallbackTargets)
                {
                    if (answerLengthHint.HasValue)
                    {
                        int answerLen = entry.Answer.Replace(" ", "").Length;
                        if (Math.Abs(answerLen - answerLengthHint.Value) > 1)
                            continue;
                    }

                    string normalizedQuestion = NormalizeText(entry.Question);
                    string normalizedAnswer = NormalizeText(entry.Answer);

                    var score = ScoreEntry(normalizedOcr, normalizedQuestion, normalizedAnswer, keywords, choices, entry.Answer);

                    if (score.SkippedByPreFilter)
                    {
                        skippedByPreFilter++;
                        continue;
                    }
                    checkedCount++;

                    int finalScore = score.Score;
                    string matchType = score.MatchType;

                    if (finalScore >= 100 && !perfectMatchFound)
                    {
                        perfectMatchFound = true;
                    }

                    if (finalScore >= 50)
                    {
                        if (topCandidates.Count < 10)
                        {
                            topCandidates.Add((entry.Question, entry.Answer, finalScore, matchType, normalizedQuestion.Length, entry.Category));
                        }
                        else
                        {
                            int minIdx = 0;
                            int minScore = topCandidates[0].Score;
                            for (int i = 1; i < topCandidates.Count; i++)
                            {
                                if (topCandidates[i].Score < minScore)
                                {
                                    minScore = topCandidates[i].Score;
                                    minIdx = i;
                                }
                            }
                            if (finalScore > minScore)
                            {
                                topCandidates[minIdx] = (entry.Question, entry.Answer, finalScore, matchType, normalizedQuestion.Length, entry.Category);
                            }
                        }
                    }
                }
            }

            sw.Stop();
            string indexStatusTopN = useIndex ? $"역색인({candidateIndices.Count})" : "전체검색";
            Log($"[PERF] 매칭 시간: {sw.ElapsedMilliseconds}ms, {indexStatusTopN}, 검사: {checkedCount}/{_entries.Count}, 스킵: {skippedByPreFilter}");
            
            int ocrLength = normalizedOcr.Length;
            topCandidates.Sort((a, b) => 
            {
                int scoreCompare = b.Score.CompareTo(a.Score);
                if (scoreCompare != 0) return scoreCompare;
                int aDiff = Math.Abs(a.QLen - ocrLength);
                int bDiff = Math.Abs(b.QLen - ocrLength);
                return aDiff.CompareTo(bDiff);
            });
            
            Log($"상위 매칭 후보 (최소 점수: {minimumScore}):");
            for (int i = 0; i < Math.Min(3, topCandidates.Count); i++)
            {
                var candidate = topCandidates[i];
                Log($"  {i + 1}. [{candidate.Score}%][{candidate.MatchType}] Q: {TruncateForLog(candidate.Question, 40)} -> A: {candidate.Answer}");
            }

            // === 4단계: 상위 N개 결과 반환 ===
            if (topCandidates.Count > 0)
            {
                var best = topCandidates[0];
                int secondScore = topCandidates.Count > 1 ? topCandidates[1].Score : 0;
                int scoreDiff = best.Score - secondScore;

                bool meetsMinimum = best.Score >= minimumScore;
                bool hasSignificantLead = best.Score >= 65 && scoreDiff >= 15;

                if (meetsMinimum || hasSignificantLead)
                {
                    Log($"[SUCCESS] 매칭 성공");

                    for (int i = 0; i < Math.Min(maxCount, topCandidates.Count); i++)
                    {
                        var candidate = topCandidates[i];
                        results.Candidates.Add(new MatchResult
                        {
                            Question = candidate.Question,
                            Answer = candidate.Answer,
                            Category = candidate.Category,
                            Score = candidate.Score,
                            Rank = i + 1
                        });
                    }
                }
                else
                {
                    Log($"[FAIL] 매칭 실패: 기준 미달");
                }
            }

            // 문제 본문이 가려진(검은 줄 등) 경우: 보기만으로 역추적
            if (results.Candidates.Count == 0)
            {
                var choiceFallback = FindByChoicesFallback(cleanedText, choices, answerLengthHint);
                for (int i = 0; i < Math.Min(maxCount, choiceFallback.Count); i++)
                {
                    choiceFallback[i].Rank = i + 1;
                    results.Candidates.Add(choiceFallback[i]);
                }
            }

            return results;
        }

        /// <summary>
        /// 문제 본문이 검은 줄 등으로 가려져 OCR이 깨지거나 사라졌을 때,
        /// 깨끗하게 읽힌 보기(1~4번)를 정답으로 가진 항목을 역으로 찾는다.
        /// 본문이 멀쩡한 화면에서는 동작하지 않는다 (DB에 없는 문제를 엉뚱한 답으로 채우지 않기 위해).
        /// </summary>
        private List<MatchResult> FindByChoicesFallback(string cleanedText, List<string> choices, int? answerLengthHint)
        {
            var results = new List<MatchResult>();
            // 보기가 2개 이하로만 읽혔으면 진짜 답이 안 보이는 보기일 수 있어 쓰지 않음
            if (choices.Count < 3) return results;

            // 보기 시작 전까지가 문제 본문
            var firstChoice = System.Text.RegularExpressions.Regex.Match(cleanedText, @"[1-4]\s*\.\s*\D");
            string body = firstChoice.Success ? cleanedText.Substring(0, firstChoice.Index) : cleanedText;
            body = System.Text.RegularExpressions.Regex.Replace(body, @"^\s*[\[<]?\s*문\s*제\s*[^\s\]>]*[\]>]?\s*", "");

            if (!IsQuestionBodyDamaged(body))
                return results;

            var choiceKeys = choices
                .Select(c => NormalizeText(c).Replace(" ", ""))
                .Where(k => k.Length >= 2)
                .ToList();
            if (choiceKeys.Count < 2) return results;
            var choiceJamo = choiceKeys.Select(ToJamo).ToList();

            string normalizedBody = NormalizeText(body);
            var hits = new List<(QuizEntry Entry, int QuestionSim)>();

            foreach (var entry in _entries)
            {
                if (answerLengthHint.HasValue &&
                    Math.Abs(entry.Answer.Replace(" ", "").Length - answerLengthHint.Value) > 1)
                    continue;

                bool matched = false;
                foreach (var answerKey in GetAnswerKeys(entry.Answer))
                {
                    for (int i = 0; i < choiceKeys.Count && !matched; i++)
                    {
                        if (answerKey == choiceKeys[i])
                            matched = true;
                        else if (answerKey.Length >= 3 && choiceKeys[i].Length >= 3 &&
                                 Math.Abs(answerKey.Length - choiceKeys[i].Length) <= 1 &&
                                 Fuzz.Ratio(ToJamo(answerKey), choiceJamo[i]) >= 85) // 첩→접 같은 자모 1개 오인식 허용
                            matched = true;
                    }
                    if (matched) break;
                }
                if (!matched) continue;

                int questionSim = normalizedBody.Length >= 2
                    ? Fuzz.PartialRatio(normalizedBody, NormalizeText(entry.Question))
                    : 0;
                hits.Add((entry, questionSim));
            }

            if (hits.Count == 0)
            {
                Log("[CHOICE-FALLBACK] 본문 손상 감지, 그러나 보기와 일치하는 정답 없음");
                return results;
            }

            // 같은 답끼리 묶고, 남아 있는 본문 조각과 가장 비슷한 질문 순으로 정렬
            var byAnswer = hits
                .GroupBy(h => NormalizeText(h.Entry.Answer).Replace(" ", ""))
                .Select(g => g.OrderByDescending(h => h.QuestionSim).First())
                .OrderByDescending(h => h.QuestionSim)
                .ToList();

            int lead = byAnswer.Count > 1 ? byAnswer[0].QuestionSim - byAnswer[1].QuestionSim : 100;
            for (int i = 0; i < byAnswer.Count; i++)
            {
                // 답이 하나뿐이면 85, 여럿이면 본문 조각 유사도 차이만큼 가산 (최대 85)
                int score = byAnswer.Count == 1 ? 85 : (i == 0 ? 70 + Math.Min(15, lead) : 60);
                results.Add(new MatchResult
                {
                    Question = byAnswer[i].Entry.Question,
                    Answer = byAnswer[i].Entry.Answer,
                    Category = byAnswer[i].Entry.Category,
                    Score = score
                });
            }

            Log($"[CHOICE-FALLBACK] 본문 손상 → 보기로 역추적: 후보 답 {byAnswer.Count}개");
            for (int i = 0; i < Math.Min(3, byAnswer.Count); i++)
                Log($"  {i + 1}. [본문유사 {byAnswer[i].QuestionSim}%] Q: {TruncateForLog(byAnswer[i].Entry.Question, 40)} -> A: {byAnswer[i].Entry.Answer}");

            return results;
        }

        /// <summary>
        /// 문제 본문이 거의 사라졌거나(한글 6자 미만) 깨진 문자 비율이 높으면 손상으로 본다.
        /// </summary>
        internal static bool IsQuestionBodyDamaged(string body)
        {
            int hangul = System.Text.RegularExpressions.Regex.Matches(body, "[가-힣]").Count;
            if (hangul < 6) return true;

            string compact = System.Text.RegularExpressions.Regex.Replace(body, @"\s", "");
            if (compact.Length == 0) return true;

            int garbage = System.Text.RegularExpressions.Regex.Matches(compact,
                @"[^가-힣a-zA-Z0-9?？.,'""()!~·:%/\-]").Count;
            return (double)garbage / compact.Length >= 0.12;
        }

        /// <summary>
        /// 정답 비교용 키: 원본 + 닉네임/별표/슬래시 꼬리 제거본 (공백 제거, 정규화)
        /// </summary>
        internal static IEnumerable<string> GetAnswerKeys(string answer)
        {
            string raw = NormalizeText(answer).Replace(" ", "");
            if (raw.Length >= 2) yield return raw;

            string core = answer;
            int slash = core.IndexOf('/');
            if (slash > 0) core = core.Substring(0, slash);
            int star = core.IndexOfAny(new[] { '★', '☆', '*', '※', '•', '▪', '▫' });
            if (star > 0) core = core.Substring(0, star);
            int hyphen = core.IndexOf(" -", StringComparison.Ordinal);
            if (hyphen > 0) core = core.Substring(0, hyphen);

            string coreKey = NormalizeText(core).Replace(" ", "");
            if (coreKey.Length >= 2 && coreKey != raw) yield return coreKey;

            // "시너지-닉네임"처럼 공백 없는 하이픈 꼬리
            int bareHyphen = core.IndexOf('-');
            if (bareHyphen > 0)
            {
                string headKey = NormalizeText(core.Substring(0, bareHyphen)).Replace(" ", "");
                if (headKey.Length >= 2 && headKey != raw && headKey != coreKey) yield return headKey;
            }
        }

        /// <summary>
        /// 한글 음절을 초/중/종성 자모로 분해 (자모 단위 유사도 비교용)
        /// </summary>
        internal static string ToJamo(string text)
        {
            var sb = new StringBuilder(text.Length * 3);
            foreach (char ch in text)
            {
                if (ch >= '가' && ch <= '힣')
                {
                    int code = ch - 0xAC00;
                    sb.Append((char)(0x1100 + code / 588));
                    sb.Append((char)(0x1161 + (code % 588) / 28));
                    int jong = code % 28;
                    if (jong > 0) sb.Append((char)(0x11A7 + jong));
                }
                else
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }
        
        /// <summary>
        /// 개별 항목에 대한 점수 계산 (FindBestMatch/FindTopMatches 공통)
        /// </summary>
        private EntryScore ScoreEntry(
            string normalizedOcr, string normalizedQuestion, string normalizedAnswer,
            List<string> keywords, List<string> choices, string? rawAnswer = null)
        {
            var result = new EntryScore();

            // === Quick Pre-filtering ===
            int partialScore = Fuzz.PartialRatio(normalizedOcr, normalizedQuestion);
            if (partialScore < 40)
            {
                result.SkippedByPreFilter = true;
                return result;
            }

            // 상세 Fuzzy 계산
            int tokenScore = Fuzz.TokenSetRatio(normalizedOcr, normalizedQuestion);
            int weightedScore = Fuzz.WeightedRatio(normalizedOcr, normalizedQuestion);
            int fuzzyScore = Math.Max(Math.Max(partialScore, tokenScore), weightedScore);

            // 길이 비율 페널티
            int ocrLen = normalizedOcr.Length;
            int qLen = normalizedQuestion.Length;
            if (qLen > 0 && ocrLen > qLen * 5)
            {
                double ratio = (double)ocrLen / qLen;
                double penalty = Math.Min(0.5, (ratio - 5) * 0.05);
                fuzzyScore = (int)(fuzzyScore * (1 - penalty));
            }

            // Containment bonus
            int containmentScore = 0;
            if (normalizedQuestion.Length >= 5)
            {
                if (normalizedOcr.Contains(normalizedQuestion))
                    containmentScore = 95;
                else if (normalizedQuestion.Contains(normalizedOcr) && normalizedOcr.Length >= 15)
                    containmentScore = 90;
            }

            // Choice-based matching
            int choiceScore = 0;
            if (choices.Count >= 2)
            {
                foreach (var choice in choices)
                {
                    string normalizedChoice = NormalizeText(choice);
                    int answerMatch = Fuzz.Ratio(normalizedChoice, normalizedAnswer);

                    if (answerMatch >= 80)
                    {
                        int questionContainsChoices = 0;
                        foreach (var c in choices)
                        {
                            if (normalizedQuestion.Contains(NormalizeText(c)))
                                questionContainsChoices++;
                        }

                        if (fuzzyScore >= 60)
                        {
                            choiceScore = questionContainsChoices >= 2
                                ? Math.Max(choiceScore, fuzzyScore + 15)
                                : Math.Max(choiceScore, fuzzyScore + 10);
                        }
                        else
                        {
                            choiceScore = Math.Max(choiceScore, 70);
                        }
                    }
                }
            }

            // Keyword matching
            int keywordScore = 0;
            if (keywords.Count >= 2)
            {
                int matchedKeywords = 0;
                foreach (var keyword in keywords)
                {
                    if (normalizedQuestion.Contains(keyword) || normalizedAnswer.Contains(keyword))
                        matchedKeywords++;
                }

                if (keywords.Count > 0)
                {
                    keywordScore = (matchedKeywords * 100) / keywords.Count;
                    if (keywordScore < 50) keywordScore = 0;
                }
            }

            // Final score = max of all methods
            int finalScore = Math.Max(Math.Max(Math.Max(fuzzyScore, choiceScore), keywordScore), containmentScore);
            string matchType = finalScore == containmentScore ? "Contain" :
                               finalScore == fuzzyScore ? "Fuzzy" :
                               finalScore == choiceScore ? "Choice" : "Keyword";

            // 핵심 글자 확인: 족보 질문의 영문·숫자 낱말("로마 숫자 X는…"의 X)이 화면에 없으면 다른 문제다.
            // 한 글자만 다른 문제("로마 숫자 V는…")가 거의 만점으로 맞아 엉뚱한 답이 나오던 것을 막는다.
            if (finalScore > KeyTokenMismatchCap && !HasAllKeyTokens(normalizedOcr, normalizedQuestion))
            {
                finalScore = KeyTokenMismatchCap;
                matchType = "KeyTokenMiss";
            }

            // 보기 확인: 보기 4개가 다 읽혔는데 족보 답이 그중에 없으면, 질문 틀만 같은 다른 문제다
            // ("협동조합의 특징으로 알맞은 것은?"에 "건선의 특징으로 알맞은 것은?"의 답이 나오던 것).
            // 족보 질문이 화면에 글자 그대로 들어 있을 때(Contain)는 믿고 둔다.
            if (finalScore > KeyTokenMismatchCap && containmentScore == 0 && rawAnswer != null &&
                choices.Count >= 4 && !AnswerAmongChoices(rawAnswer, choices))
            {
                finalScore = KeyTokenMismatchCap;
                matchType = "AnswerNotInChoices";
            }

            result.Score = finalScore;
            result.MatchType = matchType;
            result.SkippedByPreFilter = false;
            return result;
        }

        private static bool AnswerAmongChoices(string rawAnswer, List<string> choices)
        {
            var keys = GetAnswerKeys(rawAnswer).Where(k => k.Length >= 2).ToList();
            foreach (var choice in choices)
            {
                if (QuestionCollector.AnswersEquivalent(rawAnswer, choice, 80, 2)) return true;
                // 마지막 보기 뒤에 화면 잡음이 붙어 읽힌 경우("660년 맛밤")
                string compact = NormalizeText(choice).Replace(" ", "");
                if (keys.Any(k => compact.Contains(k))) return true;
                // 족보 답이 잘려 저장된 경우("내용을 알아이" ← "내용을 알아야 할 사람"): 보기 앞부분과 비교
                if (keys.Any(k => k.Length >= 3 && compact.Length > k.Length &&
                                  Fuzz.Ratio(ToJamo(k), ToJamo(compact.Substring(0, k.Length))) >= 80)) return true;
            }
            return false;
        }

        private const int KeyTokenMismatchCap = 60; // 통과 기준(80, 큰 차이 65)보다 낮게
        private static readonly System.Text.RegularExpressions.Regex KeyTokenRegex =
            new(@"[a-z0-9]+", System.Text.RegularExpressions.RegexOptions.Compiled);
        private string? _keyTokenOcrSource;
        private HashSet<string> _keyTokenOcrSet = new();

        /// <summary>OCR이 흔히 헷갈리는 글자를 한쪽으로 모은다 (두 글자 이상: O↔0, I·l↔1)</summary>
        private static string FoldKeyToken(string token) =>
            token.Length == 1
                ? (token == "l" ? "i" : token) // 한 글자는 I·l만 같게 본다 — 숫자로 바꾸면 L이 보기 번호 "1."과 같아진다
                : token.Replace('o', '0').Replace('i', '1').Replace('l', '1');

        /// <summary>족보 질문의 영문·숫자 낱말이 모두 화면 글자에 있는가 (입력은 NormalizeText를 거친 소문자)</summary>
        private bool HasAllKeyTokens(string normalizedOcr, string normalizedQuestion)
        {
            var questionTokens = KeyTokenRegex.Matches(normalizedQuestion);
            if (questionTokens.Count == 0) return true;

            if (!ReferenceEquals(_keyTokenOcrSource, normalizedOcr))
            {
                var set = new HashSet<string>();
                foreach (System.Text.RegularExpressions.Match m in KeyTokenRegex.Matches(normalizedOcr))
                    set.Add(FoldKeyToken(m.Value));
                _keyTokenOcrSet = set;
                _keyTokenOcrSource = normalizedOcr;
            }

            foreach (System.Text.RegularExpressions.Match m in questionTokens)
            {
                string token = FoldKeyToken(m.Value);
                if (token.Trim('0').Length == 0) continue;      // "OO", "0000" 같은 빈칸 표시는 건너뜀
                if (_keyTokenOcrSet.Contains(token)) continue;
                // 숫자는 그대로 있어야 한다 ("100"과 "10"은 다른 문제). 영문이 섞인 긴 낱말만 한 글자 오독을 봐준다
                if (token.Length >= 3 && !m.Value.All(char.IsDigit))
                {
                    // 긴 낱말은 한 글자 오독까지 봐준다
                    bool close = false;
                    foreach (var ocrToken in _keyTokenOcrSet)
                    {
                        if (Math.Abs(ocrToken.Length - token.Length) <= 1 &&
                            Fuzz.Ratio(ocrToken, token) >= (token.Length >= 5 ? 75 : 65)) { close = true; break; }
                    }
                    if (close) continue;
                }
                return false;
            }
            return true;
        }

        /// <summary>
        /// OCR 텍스트에서 보기(1. xxx 2. xxx 형태)를 추출
        /// </summary>
        private static List<string> ExtractChoices(string text)
        {
            // 보정 ⑴ — 보기 번호(1. 2. 3. 4.) 마커가 모두 또렷하면 번호순으로 재조립한다.
            // OCR이 세로 칸을 "1.기름 3.설탕 2.소금 4.식초"처럼 어긋나게 읽어도 번호 기준으로 복원.
            var parsed = OcrPostproc.ParseOptions(text);
            if (parsed.Options != null)
            {
                var ordered = new List<string>();
                foreach (var opt in parsed.Options)
                {
                    var o = (opt ?? string.Empty).Trim();
                    if (o.Length >= 2) ordered.Add(o);
                }
                if (ordered.Count >= 2) return ordered; // 1~4 복원 성공
            }

            // 폴백: 1~4가 모두 또렷하지 않으면 기존 정규식 유지(회귀 방지).
            var choices = new List<string>();

            // Pattern: 1. xxx 2. xxx 3. xxx 4. xxx 또는 1.xxx 2.xxx
            var pattern = @"[1-4]\s*[.\.]\s*([^\d]{2,30})(?=[1-4]\s*[.\.]|$)";
            var matches = System.Text.RegularExpressions.Regex.Matches(text, pattern);
            
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                if (match.Groups.Count > 1)
                {
                    string choice = match.Groups[1].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(choice) && choice.Length >= 2)
                    {
                        choices.Add(choice);
                    }
                }
            }
            
            return choices;
        }
        
        /// <summary>
        /// 텍스트에서 의미있는 키워드 추출 (2글자 이상 한글 단어)
        /// </summary>
        private static List<string> ExtractKeywords(string text)
        {
            var keywords = new List<string>();
            
            // 한글 단어 추출 (2글자 이상)
            var pattern = @"[가-힣]{2,}";
            var matches = System.Text.RegularExpressions.Regex.Matches(text, pattern);
            
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                string word = match.Value;
                // 일반적인 조사나 어미 제외
                if (!IsCommonWord(word))
                {
                    keywords.Add(word);
                }
            }

            // 영문 단어 추출 (2글자 이상)
            var engMatches = System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), @"[a-z]{2,}");
            foreach (System.Text.RegularExpressions.Match match in engMatches)
            {
                keywords.Add(match.Value);
            }

            // 숫자 추출 (연도 등, 2글자 이상)
            var numMatches = System.Text.RegularExpressions.Regex.Matches(text, @"\d{2,}");
            foreach (System.Text.RegularExpressions.Match match in numMatches)
            {
                keywords.Add(match.Value);
            }

            return keywords.Distinct().Take(15).ToList();
        }
        
        /// <summary>
        /// 일반적인 조사/어미 등 무의미한 단어 체크
        /// </summary>
        private static bool IsCommonWord(string word)
        {
            return _commonWords.Contains(word);
        }
        
        private static string TruncateForLog(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return text.Length <= maxLength ? text : text.Substring(0, maxLength) + "...";
        }

        /// <summary>
        /// OCR 텍스트의 화면 타입 분류 및 전처리
        /// </summary>
        public static ScreenClassification ClassifyScreen(string ocrText)
        {
            var result = new ScreenClassification { Type = ScreenType.Unknown };

            if (string.IsNullOrWhiteSpace(ocrText))
                return result;

            string text = ocrText.Trim();

            // 1. 시스템 메시지 감지 (우선순위 높음)
            if (IsSystemMessage(text))
            {
                result.Type = ScreenType.SystemMessage;
                return result;
            }

            // 2. 정답 화면 감지
            string? extractedAnswer = TryExtractAnswer(text);
            if (extractedAnswer != null)
            {
                result.Type = ScreenType.Answer;
                result.ExtractedAnswer = extractedAnswer;
                return result;
            }

            // 3. 매크로 방지 화면 감지 (OCR 품질 체크)
            if (IsAntiMacroScreen(text))
            {
                result.Type = ScreenType.AntiMacro;
                return result;
            }

            // 4. 문제 화면으로 판단
            result.Type = ScreenType.Question;
            result.AnswerLength = ExtractAnswerLength(text);
            result.CleanedText = CleanQuestionText(text);

            return result;
        }

        /// <summary>
        /// 시스템 메시지 여부 확인
        /// </summary>
        private static bool IsSystemMessage(string text)
        {
            var systemPatterns = new[]
            {
                // 기존 패턴
                @"시상식",
                @"상금으로.*원을",
                @"경험치를.*만큼",
                @"문제를\s*모두\s*풀었습니다",
                @"다시\s*시작해\s*?주세요",
                @"대단한\s*실력",
                @"기쁜\s*소식",
                @"재널\s*변경",
                @"방정보",
                @"에\s*관한\s*문제입니다\.?\s*$",  // "<문제 N> "xxx"에 관한 문제입니다." 형태

                // 게임 UI 메시지 (로그 분석으로 추가)
                @"사용자\s*대기중",
                @"오신\s*것을\s*환영",
                @"오신것을\s*환영",
                @"게임을\s*시작할\s*수\s*있습니다",
                @"게임을\s*시작하기\s*위해",
                @"틀리게\s*되면",
                @"틀리게되면",
                @"더\s*이상\s*문제를\s*푸실",
                @"정답\s*번호를\s*클릭",
                @"올라오는\s*정답",
                @"주관식으로\s*문제를",
                @"객관식으로\s*문제를",
                
                // 숫자 포함 대기 메시지 (매칭 리소스 낭비 방지)
                @"현재\s*\d+\s*명으로.*게임",           // "현재 5명으로, 게임을..."
                @"\d+\s*명이\s*더\s*들어와야",          // "1명이 더 들어와야..."
                @"님이\s*선두입니다",                    // "xxx님이 선두입니다"
                @"PLAYING|WAITING|CHANNEL",              // 게임 UI 텍스트
            };

            foreach (var pattern in systemPatterns)
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(text, pattern,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 정답 화면에서 정답 추출 시도
        /// </summary>
        private static string? TryExtractAnswer(string text)
        {
            // 패턴: "[정 답] 정답은 XXX" 또는 "정답은 XXX 입니다"
            var patterns = new[]
            {
                @"\[정\s*답\]\s*정답은\s+([^\s\[]+)",           // [정 답] 정답은 XXX
                @"정답은\s+([가-힣a-zA-Z0-9]+)\s*(입니다|!|$)", // 정답은 XXX 입니다
            };

            foreach (var pattern in patterns)
            {
                var match = System.Text.RegularExpressions.Regex.Match(text, pattern);
                if (match.Success && match.Groups.Count > 1)
                {
                    string answer = match.Groups[1].Value.Trim();
                    // 유효한 정답인지 확인 (2글자 이상, 특수문자 제외)
                    if (answer.Length >= 2 && System.Text.RegularExpressions.Regex.IsMatch(answer, @"^[가-힣a-zA-Z0-9]+$"))
                    {
                        return answer;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// 매크로 방지 화면 감지 (OCR 품질 기반)
        /// </summary>
        private static bool IsAntiMacroScreen(string text)
        {
            // 1. "이미지에 적힌 글자" 패턴 감지
            if (System.Text.RegularExpressions.Regex.IsMatch(text, @"이미.{0,3}에\s*적.{0,3}글자"))
                return true;

            // 2. OCR 품질 점수 계산
            int totalChars = text.Length;
            if (totalChars < 10) return false;

            // 한글, 영문, 숫자, 공백만 카운트
            int validChars = System.Text.RegularExpressions.Regex.Matches(text, @"[가-힣a-zA-Z0-9\s]").Count;
            double validRatio = (double)validChars / totalChars;

            // 의미없는 문자가 40% 이상이면 매크로 방지로 판단
            if (validRatio < 0.6)
                return true;

            // 3. 깨진 한글 패턴 감지 (자음/모음만 연속)
            int brokenKorean = System.Text.RegularExpressions.Regex.Matches(text, @"[ㄱ-ㅎㅏ-ㅣ]{2,}").Count;
            if (brokenKorean >= 3)
                return true;

            return false;
        }

        /// <summary>
        /// OCR 텍스트에서 글자수 힌트 추출
        /// </summary>
        private static int? ExtractAnswerLength(string text)
        {
            // 패턴: (4글자), (3글자), 4글자, OOO(3개) 등
            var patterns = new[]
            {
                @"\((\d+)\s*글자\)",     // (4글자)
                @"(\d+)\s*글자",          // 4글자
                @"O{2,}",                 // OOO -> 3글자
                @"○{2,}",                 // ○○○ -> 3글자
                @"0{2,}(?=라\s*한다)",    // 0000라 한다 -> 4글자
            };

            // 숫자로 명시된 경우
            foreach (var pattern in patterns.Take(2))
            {
                var match = System.Text.RegularExpressions.Regex.Match(text, pattern);
                if (match.Success && match.Groups.Count > 1)
                {
                    if (int.TryParse(match.Groups[1].Value, out int length) && length >= 2 && length <= 10)
                        return length;
                }
            }

            // O 또는 ○ 개수로 추정 (숫자 0 제외 - "500" 같은 숫자가 오인식되는 것 방지)
            var oMatch = System.Text.RegularExpressions.Regex.Match(text, @"[O○]{2,}");
            if (oMatch.Success && oMatch.Value.Length >= 2 && oMatch.Value.Length <= 10)
                return oMatch.Value.Length;

            // OCR이 ○를 0으로 오인식한 경우 - "라 한다" 컨텍스트가 있을 때만 인정
            var zeroMatch = System.Text.RegularExpressions.Regex.Match(text, @"0{2,}(?=라\s*한다)");
            if (zeroMatch.Success && zeroMatch.Value.Length >= 2 && zeroMatch.Value.Length <= 10)
                return zeroMatch.Value.Length;

            return null;
        }

        /// <summary>
        /// 문제 텍스트에서 포맷 텍스트 제거 (질문 핵심부만 추출)
        /// </summary>
        internal static string CleanQuestionText(string text)
        {
            string result = text;

            // 1. 출제자 정보 제거: "출제자 : XXX", "출제자: XXX"
            result = System.Text.RegularExpressions.Regex.Replace(result,
                @"출제자\s*[:：]\s*\S+\s*", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            // 2. 문제 마커 제거: [문제], [문제], <문제 N>
            result = System.Text.RegularExpressions.Regex.Replace(result,
                @"\[문제\]|\[문제\s*\]|<문제\s*\d*>", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            // 3. 글자수 힌트 제거: (4글자), (3글자)
            result = System.Text.RegularExpressions.Regex.Replace(result,
                @"\(\d+\s*글자\)", "");

            // 4. 정답 형식 힌트 제거: (맞다 or 아니다)
            result = System.Text.RegularExpressions.Regex.Replace(result,
                @"\(맞다\s*(or|또는)\s*아니다\)", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            // 5. 카테고리 안내 제거: "xxx"에 관한 문제입니다
            // Regex: "([^"]+)"에 관한 문제
            result = System.Text.RegularExpressions.Regex.Replace(result,
                "\"[^\"]+\"에\\s*관한\\s*문제입니다\\.?", "");

            // 6. 앞뒤 공백 및 연속 공백 정리
            result = System.Text.RegularExpressions.Regex.Replace(result.Trim(), @"\s+", " ");

            return result;
        }

        internal static string NormalizeText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            // Step 0: 보정 ⑵ — 한자를 "삭제" 대신 "한글 읽기"로 치환한다.
            // OCR 텍스트와 족보(CSV) 질문 양쪽이 이 함수를 거치므로, 서로 다른 한자 질문이
            // 같은 키로 충돌("廣州의 독음은?" vs "乖愎의 독음은?")하던 문제를 분리한다.
            // 사전(1583자)에 없는 한자는 원형 유지 → 아래 Step 2의 \w가 그대로 보존한다.
            text = OcrPostproc.HanjaToReading(text);

            // Step 1: Fix common OCR misrecognitions
            var result = text
                .Replace('|', 'l')     // 파이프 -> l
                .Replace('`', '\'')   // 백틱 -> 작은따옴표
                .Replace('~', '-');    // 물결 -> 하이픈
            
            // Step 1A: Fix number-related OCR errors (숫자 관련 OCR 오류 보정)
            // 온도 표기 오류 수정
            result = System.Text.RegularExpressions.Regex.Replace(result, @"(\d+)로C", "$1℃");     // 2로C -> 2℃
            result = System.Text.RegularExpressions.Regex.Replace(result, @"(\d+)도C", "$1℃");     // 25도C -> 25℃
            result = System.Text.RegularExpressions.Regex.Replace(result, @"(\d+)結C", "$1℃");     // 37結C -> 37℃
            result = result.Replace("결C", "℃").Replace("도C", "℃");                               // 결C, 도C -> ℃
            
            // 흔한 단어 오인식 수정
            result = System.Text.RegularExpressions.Regex.Replace(result, @"입루출저빅", "입출력");  // 입출력 오인식
            result = System.Text.RegularExpressions.Regex.Replace(result, @"ß루출저빅", "입출력");   // 입출력 오인식 변형
            
            // Step 2: Remove special characters but keep Korean, English, numbers
            result = System.Text.RegularExpressions.Regex.Replace(result, @"[^\w\s가-힣ㄱ-ㅎㅏ-ㅣ]", " ");
            
            // Step 3: Remove extra whitespace and normalize
            result = System.Text.RegularExpressions.Regex.Replace(result.Trim(), @"\s+", " ");
            
            // Step 4: Convert to lowercase for comparison
            return result.ToLowerInvariant();
        }
    }
}
