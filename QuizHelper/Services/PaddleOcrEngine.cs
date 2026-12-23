using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace QuizHelper.Services
{
    /// <summary>
    /// PaddleOCR(PP-OCR) ONNX 모델로 글자를 읽는 시험용 엔진. 블로직 통합 족보 PC와 같은 공개 모델을 쓴다:
    ///   det.onnx  = PP-OCRv5 mobile 글자 위치 찾기
    ///   rec.onnx  = 한국어 글자 읽기 (+ dict.txt)
    ///   hanja_rec.onnx = 번체 한자 읽기 (+ hanja_dict.txt, 있으면 한국어 읽기가 자신 없을 때만 사용)
    /// 모델 폴더가 있을 때만 <see cref="OcrService"/>가 이 엔진을 쓴다 — 없으면 예전처럼 Windows OCR.
    /// </summary>
    public sealed class PaddleOcrEngine : IDisposable
    {
        public const string ModelFolderName = "ocr_models";

        // 위치 찾기(DB) 설정 — PaddleOCR 기본값
        private const float BinThresh = 0.3f;
        private const float BoxThresh = 0.5f;
        private const float UnclipRatio = 1.6f;
        private const int MaxSide = 1280;      // 위치 찾기에 넣는 그림의 긴 변 한도
        private const float MaxUpscale = 2.0f; // 작은 캡처는 이만큼까지 키워서 넣는다
        private const int RecHeight = 48;
        private const int RecMaxWidth = 1600;
        private const float HanjaTryBelow = 0.80f; // 한국어 읽기 확신이 이보다 낮으면 한자 읽기도 해 본다

        private readonly InferenceSession _det;
        private readonly Recognizer _korean;
        private readonly Recognizer? _hanja;
        private readonly object _lock = new();

        public static string? FindModelFolder()
        {
            foreach (var dir in new[]
            {
                Path.Combine(AppContext.BaseDirectory, ModelFolderName),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuizHelper", ModelFolderName),
            })
            {
                if (File.Exists(Path.Combine(dir, "det.onnx")) &&
                    File.Exists(Path.Combine(dir, "rec.onnx")) &&
                    File.Exists(Path.Combine(dir, "dict.txt")))
                    return dir;
            }
            return null;
        }

        public PaddleOcrEngine(string modelFolder)
        {
            var options = new SessionOptions
            {
                // 게임과 같이 도니까 CPU를 다 쓰지 않는다
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            };
            _det = new InferenceSession(Path.Combine(modelFolder, "det.onnx"), options);
            _korean = new Recognizer(Path.Combine(modelFolder, "rec.onnx"), Path.Combine(modelFolder, "dict.txt"), options);

            string hanjaModel = Path.Combine(modelFolder, "hanja_rec.onnx");
            string hanjaDict = Path.Combine(modelFolder, "hanja_dict.txt");
            if (File.Exists(hanjaModel) && File.Exists(hanjaDict))
                _hanja = new Recognizer(hanjaModel, hanjaDict, options);
        }

        /// <summary>그림에서 읽은 글자. 줄은 위→아래, 한 줄 안은 왼쪽→오른쪽 순서로 이어 붙인다.</summary>
        public string Recognize(Bitmap source)
        {
            lock (_lock)
            {
                using var bgr = ToBgr24(source);
                var boxes = Detect(bgr);
                if (boxes.Count == 0) return string.Empty;

                var pieces = new List<(Rectangle Box, string Text)>();
                foreach (var box in boxes)
                {
                    using var crop = bgr.Clone(box, PixelFormat.Format24bppRgb);
                    var (text, conf) = _korean.Read(crop);
                    if (_hanja != null && (conf < HanjaTryBelow || text.Length == 0))
                    {
                        var (hText, hConf) = _hanja.Read(crop);
                        if (hConf > conf && hText.Any(IsHanja)) { text = hText; conf = hConf; }
                    }
                    if (conf < 0.3f) continue;
                    text = text.Trim();
                    if (text.Length > 0) pieces.Add((box, text));
                }
                return JoinInReadingOrder(pieces);
            }
        }

        private static bool IsHanja(char c) => c >= 0x4E00 && c <= 0x9FFF;

        // ------------------------------------------------------------------ 위치 찾기

        private List<Rectangle> Detect(Bitmap bgr)
        {
            int w = bgr.Width, h = bgr.Height;
            float scale = Math.Min(MaxUpscale, (float)MaxSide / Math.Max(w, h));
            int dw = Math.Max(32, (int)Math.Round(w * scale / 32.0) * 32);
            int dh = Math.Max(32, (int)Math.Round(h * scale / 32.0) * 32);

            using var resized = Resize(bgr, dw, dh);
            // PaddleOCR과 같은 정규화: BGR 순서 그대로 (x/255 - mean) / std
            var input = ToTensor(resized,
                new[] { 0.485f, 0.456f, 0.406f },
                new[] { 0.229f, 0.224f, 0.225f });

            using var results = _det.Run(new[] { NamedOnnxValue.CreateFromTensor(_det.InputMetadata.Keys.First(), input) });
            var prob = results.First().AsTensor<float>();
            var dims = prob.Dimensions;
            int ph = dims[dims.Length - 2], pw = dims[dims.Length - 1];
            float[] map = prob.ToArray();

            var boxes = new List<Rectangle>();
            var visited = new bool[pw * ph];
            var stack = new Stack<int>();
            for (int start = 0; start < map.Length; start++)
            {
                if (visited[start] || map[start] <= BinThresh) continue;

                // 이어진 덩어리 하나를 훑는다
                int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1, count = 0;
                double sum = 0;
                visited[start] = true;
                stack.Push(start);
                while (stack.Count > 0)
                {
                    int p = stack.Pop();
                    int px = p % pw, py = p / pw;
                    count++; sum += map[p];
                    if (px < minX) minX = px;
                    if (px > maxX) maxX = px;
                    if (py < minY) minY = py;
                    if (py > maxY) maxY = py;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = py + dy;
                        if (ny < 0 || ny >= ph) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = px + dx;
                            if (nx < 0 || nx >= pw) continue;
                            int n = ny * pw + nx;
                            if (visited[n] || map[n] <= BinThresh) continue;
                            visited[n] = true;
                            stack.Push(n);
                        }
                    }
                }

                int bw = maxX - minX + 1, bh = maxY - minY + 1;
                if (Math.Min(bw, bh) < 3) continue;
                if (sum / count < BoxThresh) continue;

                // 모델은 글자보다 안쪽으로 줄어든 영역을 내놓는다 → 되돌려 넓힌다
                float d = bw * bh * UnclipRatio / (2f * (bw + bh));
                float x0 = (minX - d) * w / pw, y0 = (minY - d) * h / ph;
                float x1 = (maxX + 1 + d) * w / pw, y1 = (maxY + 1 + d) * h / ph;
                int rx0 = Math.Clamp((int)Math.Floor(x0), 0, w - 1), ry0 = Math.Clamp((int)Math.Floor(y0), 0, h - 1);
                int rx1 = Math.Clamp((int)Math.Ceiling(x1), rx0 + 1, w), ry1 = Math.Clamp((int)Math.Ceiling(y1), ry0 + 1, h);
                if (rx1 - rx0 < 4 || ry1 - ry0 < 4) continue;
                boxes.Add(Rectangle.FromLTRB(rx0, ry0, rx1, ry1));
            }
            return boxes;
        }

        // ------------------------------------------------------------------ 읽는 순서

        private static string JoinInReadingOrder(List<(Rectangle Box, string Text)> pieces)
        {
            if (pieces.Count == 0) return string.Empty;
            var sorted = pieces.OrderBy(p => p.Box.Top + p.Box.Height / 2.0).ToList();
            var lines = new List<List<(Rectangle Box, string Text)>>();
            foreach (var piece in sorted)
            {
                double cy = piece.Box.Top + piece.Box.Height / 2.0;
                var line = lines.Count > 0 ? lines[^1] : null;
                if (line != null)
                {
                    double lineCy = line.Average(p => p.Box.Top + p.Box.Height / 2.0);
                    double lineH = line.Average(p => (double)p.Box.Height);
                    if (Math.Abs(cy - lineCy) < Math.Min(lineH, piece.Box.Height) * 0.5)
                    {
                        line.Add(piece);
                        continue;
                    }
                }
                lines.Add(new List<(Rectangle, string)> { piece });
            }

            var sb = new StringBuilder();
            foreach (var line in lines)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(string.Join(" ", line.OrderBy(p => p.Box.Left).Select(p => p.Text)));
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ 그림 도구

        private static Bitmap ToBgr24(Bitmap source)
        {
            var copy = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(copy);
            g.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height));
            return copy;
        }

        private static Bitmap Resize(Bitmap source, int width, int height)
        {
            var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(result);
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            using var attributes = new ImageAttributes();
            attributes.SetWrapMode(WrapMode.TileFlipXY); // 가장자리가 어두워지지 않게
            g.DrawImage(source, new Rectangle(0, 0, width, height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
            return result;
        }

        /// <summary>24비트 그림 → [1,3,H,W] (채널 순서는 메모리 그대로 B,G,R). padWidth가 더 크면 오른쪽을 0으로 채운다.</summary>
        private static DenseTensor<float> ToTensor(Bitmap bgr, float[] mean, float[] std, int padWidth = 0)
        {
            int w = bgr.Width, h = bgr.Height;
            int tw = Math.Max(w, padWidth);
            var tensor = new DenseTensor<float>(new[] { 1, 3, h, tw });
            var buffer = tensor.Buffer.Span;

            var data = bgr.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var row = new byte[data.Stride];
                int plane = h * tw;
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, data.Stride);
                    int o = y * tw;
                    for (int x = 0; x < w; x++)
                    {
                        int i = x * 3;
                        buffer[o + x] = (row[i] / 255f - mean[0]) / std[0];
                        buffer[plane + o + x] = (row[i + 1] / 255f - mean[1]) / std[1];
                        buffer[2 * plane + o + x] = (row[i + 2] / 255f - mean[2]) / std[2];
                    }
                }
            }
            finally
            {
                bgr.UnlockBits(data);
            }
            return tensor;
        }

        public void Dispose()
        {
            _det.Dispose();
            _korean.Dispose();
            _hanja?.Dispose();
        }

        // ------------------------------------------------------------------ 글자 읽기 (CTC)

        private sealed class Recognizer : IDisposable
        {
            private static readonly float[] Half = { 0.5f, 0.5f, 0.5f };
            private readonly InferenceSession _session;
            private readonly string _inputName;
            private readonly string[] _chars;

            public Recognizer(string modelPath, string dictPath, SessionOptions options)
            {
                _session = new InferenceSession(modelPath, options);
                _inputName = _session.InputMetadata.Keys.First();
                // 0번 = 빈칸(blank), 그 뒤 사전 글자들, 마지막 = 띄어쓰기
                var chars = new List<string> { "" };
                chars.AddRange(File.ReadAllLines(dictPath, Encoding.UTF8).Select(l => l.TrimEnd('\r', '\n')));
                chars.Add(" ");
                _chars = chars.ToArray();
            }

            public (string Text, float Confidence) Read(Bitmap crop)
            {
                int width = Math.Clamp((int)Math.Ceiling(RecHeight * (double)crop.Width / crop.Height), 16, RecMaxWidth);
                using var resized = Resize(crop, width, RecHeight);
                var input = ToTensor(resized, Half, Half, Math.Max(width, 48));

                using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, input) });
                var output = results.First().AsTensor<float>();
                int steps = output.Dimensions[1], classes = output.Dimensions[2];
                float[] values = output.ToArray();

                var sb = new StringBuilder();
                float confSum = 0; int confCount = 0, last = 0;
                for (int t = 0; t < steps; t++)
                {
                    int best = 0; float bestValue = float.MinValue;
                    int o = t * classes;
                    for (int c = 0; c < classes; c++)
                    {
                        float v = values[o + c];
                        if (v > bestValue) { bestValue = v; best = c; }
                    }
                    if (best != 0 && best != last && best < _chars.Length)
                    {
                        sb.Append(_chars[best]);
                        confSum += bestValue; confCount++;
                    }
                    last = best;
                }
                return (sb.ToString(), confCount == 0 ? 0f : confSum / confCount);
            }

            public void Dispose() => _session.Dispose();
        }
    }
}
