using System;
using System.IO;
using System.Threading.Tasks;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace QuizHelper.Services
{
    public class OcrService
    {
        private OcrEngine? _ocrEngine;
        private readonly Language _koreanLanguage;
        private readonly Language _englishLanguage;

        // 시험용: ocr_models 폴더(det.onnx·rec.onnx·dict.txt)가 있으면 Windows OCR 대신 PaddleOCR로 읽는다.
        // %APPDATA%\QuizHelper\ocr_engine.txt 에 "windows"라고 적으면 모델이 있어도 Windows OCR을 쓴다.
        private PaddleOcrEngine? _paddle;
        public string EngineName => _paddle != null ? "PaddleOCR" : "Windows OCR";

        public OcrService()
        {
            _koreanLanguage = new Language("ko");
            _englishLanguage = new Language("en");

            InitializeEngine();
            TryInitializePaddle();
        }

        private void TryInitializePaddle()
        {
            try
            {
                string choiceFile = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuizHelper", "ocr_engine.txt");
                if (File.Exists(choiceFile) &&
                    File.ReadAllText(choiceFile).Trim().StartsWith("win", StringComparison.OrdinalIgnoreCase))
                    return;

                string? folder = PaddleOcrEngine.FindModelFolder();
                if (folder != null) _paddle = new PaddleOcrEngine(folder);
            }
            catch (Exception ex)
            {
                // 모델을 못 읽으면 조용히 Windows OCR로 돌아간다
                System.Diagnostics.Debug.WriteLine($"[OCR] PaddleOCR 초기화 실패: {ex.Message}");
                _paddle = null;
            }
        }

        private void InitializeEngine()
        {
            // Try Korean first, then English, then system default
            if (OcrEngine.IsLanguageSupported(_koreanLanguage))
            {
                _ocrEngine = OcrEngine.TryCreateFromLanguage(_koreanLanguage);
            }
            else if (OcrEngine.IsLanguageSupported(_englishLanguage))
            {
                _ocrEngine = OcrEngine.TryCreateFromLanguage(_englishLanguage);
            }
            else
            {
                // Fall back to user profile languages
                _ocrEngine = OcrEngine.TryCreateFromUserProfileLanguages();
            }

            if (_ocrEngine == null)
            {
                throw new InvalidOperationException(
                    "Failed to initialize OCR engine. Please ensure Windows OCR language packs are installed.");
            }
        }

        public async Task<string> RecognizeTextAsync(System.Drawing.Bitmap bitmap)
        {
            if (_paddle != null)
            {
                try
                {
                    // 색을 그대로 본다(확대·흑백 전처리 없이). 화면 스레드를 막지 않게 따로 돌린다.
                    using var copy = new System.Drawing.Bitmap(bitmap);
                    var paddleTask = Task.Run(() => _paddle.Recognize(copy));
                    // 한국어 PaddleOCR은 한글과 섞인 한자를 빼먹는다("廣州의 독음은?" → "의 독음은?").
                    // Windows OCR은 한자를 잘 읽으니 같이 돌려서, 한자가 보이는 화면만 Windows 결과를 쓴다.
                    string windowsText = await RecognizeWithWindowsAsync(bitmap);
                    string paddleText = await paddleTask;
                    return LooksLikeHanjaQuestion(windowsText) ? windowsText : paddleText;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[OCR] PaddleOCR 실패, Windows OCR로 읽음: {ex.Message}");
                }
            }

            return await RecognizeWithWindowsAsync(bitmap);
        }

        /// <summary>
        /// Windows OCR 글자에 진짜 한자가 있는가. Windows OCR은 영문·테두리를 낯선 한자로 잘못 읽기도 해서
        /// ("Mg" → "M黛") 한자 한 글자만으로는 믿지 않는다: 읽기 사전에 있는 한자가 2자 이상이거나,
        /// 한자 문제임을 알리는 말(한자·독음·훈음·부수)과 함께 있을 때만.
        /// </summary>
        private static bool LooksLikeHanjaQuestion(string text)
        {
            int any = 0, known = 0;
            foreach (char c in text)
            {
                if (c < 0x4E00 || c > 0x9FFF) continue;
                any++;
                string one = c.ToString();
                if (OcrPostproc.HanjaToReading(one) != one) known++;
            }
            if (known >= 2) return true;
            return any >= 1 && System.Text.RegularExpressions.Regex.IsMatch(text, "한자|독음|훈음|훈과 음|부수");
        }

        private async Task<string> RecognizeWithWindowsAsync(System.Drawing.Bitmap bitmap)
        {
            if (_ocrEngine == null)
                return string.Empty;

            // 1. 이미지 전처리: 2배 확대 및 고대비 필터 적용
            using var processedBitmap = PreprocessImage(bitmap);

            // Convert System.Drawing.Bitmap to SoftwareBitmap
            using var stream = new InMemoryRandomAccessStream();

            // Save bitmap to stream as PNG
            processedBitmap.Save(stream.AsStream(), System.Drawing.Imaging.ImageFormat.Png);
            stream.Seek(0);

            // Decode the image
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied);

            // Perform OCR
            var result = await _ocrEngine.RecognizeAsync(softwareBitmap);

            return result.Text ?? string.Empty;
        }

        /// <summary>
        /// OCR 인식률 향상을 위한 이미지 전처리
        /// 1. 2배 확대 (Upscale)
        /// 2. 그레이스케일 + 대비 증가 (Grayscale + High Contrast)
        /// 3. 줄 간격이 좁은 경우 줄 사이에 흰 여백 삽입
        /// </summary>
        private System.Drawing.Bitmap PreprocessImage(System.Drawing.Bitmap original)
        {
            // 1. 2배 확대 (Bicubic 보간법 사용)
            int width = original.Width * 2;
            int height = original.Height * 2;
            var resizedBitmap = new System.Drawing.Bitmap(width, height);

            using (var graphics = System.Drawing.Graphics.FromImage(resizedBitmap))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                graphics.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;

                // 2. ColorMatrix를 사용한 대비 증가 + 그레이스케일
                // 대비(Contrast)를 높여서 글자를 더 선명하게 만듦
                float scale = 1.5f; // 대비 강도 (1.0 = 원본, 높을수록 강함)
                float translate = -(scale - 1) / 2.0f; // 밝기 중심 보정

                var colorMatrix = new System.Drawing.Imaging.ColorMatrix(new float[][]
                {
                    new float[] {0.299f * scale, 0.299f * scale, 0.299f * scale, 0, 0}, // Red
                    new float[] {0.587f * scale, 0.587f * scale, 0.587f * scale, 0, 0}, // Green
                    new float[] {0.114f * scale, 0.114f * scale, 0.114f * scale, 0, 0}, // Blue
                    new float[] {0, 0, 0, 1, 0},
                    new float[] {translate, translate, translate, 0, 1}
                });

                var attributes = new System.Drawing.Imaging.ImageAttributes();
                attributes.SetColorMatrix(colorMatrix);

                // 확대와 동시에 필터 적용
                graphics.DrawImage(original,
                    new System.Drawing.Rectangle(0, 0, width, height),
                    0, 0, original.Width, original.Height,
                    System.Drawing.GraphicsUnit.Pixel,
                    attributes);
            }

            // 3. 줄 간격이 좁은 경우 줄 사이에 흰 여백 삽입
            var spacedBitmap = AddLineSpacing(resizedBitmap);
            if (!ReferenceEquals(spacedBitmap, resizedBitmap))
                resizedBitmap.Dispose();

            return spacedBitmap;
        }

        /// <summary>
        /// 줄 사이 간격이 너무 좁으면 흰 여백을 삽입한다.
        /// 인접한 텍스트 줄이 OCR에서 한 줄로 합쳐지거나 자모가 위아래 줄로 흘러붙는 문제를 완화.
        /// 줄이 1개 이하이거나 이미 충분히 떨어져 있으면 원본을 그대로 반환한다.
        /// </summary>
        private static System.Drawing.Bitmap AddLineSpacing(System.Drawing.Bitmap source)
        {
            int W = source.Width;
            int H = source.Height;

            // 1) 행별 어두움 분포 추출 (LockBits로 빠르게)
            byte[] pixels;
            int stride;
            int bpp = System.Drawing.Image.GetPixelFormatSize(source.PixelFormat) / 8;
            if (bpp < 3) return source; // 회색조 분석 불가하면 패스

            var rect = new System.Drawing.Rectangle(0, 0, W, H);
            var data = source.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, source.PixelFormat);
            try
            {
                stride = data.Stride;
                pixels = new byte[stride * H];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            }
            finally
            {
                source.UnlockBits(data);
            }

            // ColorMatrix로 그레이스케일 처리됐으므로 R 채널만 봐도 됨
            const int darkThreshold = 128;
            int minDarkPerRow = System.Math.Max(3, W / 100); // 행 너비의 1% 이상 어두워야 텍스트 행

            bool[] isText = new bool[H];
            for (int y = 0; y < H; y++)
            {
                int rowStart = y * stride;
                int darkCount = 0;
                for (int x = 0; x < W; x++)
                {
                    // BGRA: B=0, G=1, R=2
                    byte r = pixels[rowStart + x * bpp + 2];
                    if (r < darkThreshold)
                    {
                        darkCount++;
                        if (darkCount >= minDarkPerRow) break;
                    }
                }
                isText[y] = darkCount >= minDarkPerRow;
            }

            // 2) 텍스트 줄 경계 추출 (3px 미만 노이즈는 무시)
            var lines = new System.Collections.Generic.List<(int start, int end)>();
            int? lineStart = null;
            for (int y = 0; y < H; y++)
            {
                if (isText[y])
                {
                    if (lineStart == null) lineStart = y;
                }
                else if (lineStart != null)
                {
                    if (y - lineStart.Value >= 3)
                        lines.Add((lineStart.Value, y - 1));
                    lineStart = null;
                }
            }
            if (lineStart != null && H - lineStart.Value >= 3)
                lines.Add((lineStart.Value, H - 1));

            if (lines.Count < 2) return source;

            // 3) 목표 간격: 평균 줄 높이의 60%, 최소 8px
            int totalLineHeight = 0;
            foreach (var l in lines) totalLineHeight += l.end - l.start + 1;
            int avgLineHeight = totalLineHeight / lines.Count;
            int targetGap = System.Math.Max(8, (int)(avgLineHeight * 0.6));

            // 4) 부족한 간격만 추가하기 위한 새 이미지 높이 계산
            int extra = 0;
            for (int i = 0; i < lines.Count - 1; i++)
            {
                int existingGap = lines[i + 1].start - lines[i].end - 1;
                if (existingGap < targetGap)
                    extra += targetGap - existingGap;
            }

            if (extra == 0) return source; // 이미 충분히 떨어짐

            // 5) 새 이미지 합성
            int newH = H + extra;
            var output = new System.Drawing.Bitmap(W, newH);
            using (var g = System.Drawing.Graphics.FromImage(output))
            {
                g.Clear(System.Drawing.Color.White);

                int srcY = 0;
                int dstY = 0;
                for (int i = 0; i < lines.Count; i++)
                {
                    int copyEnd = lines[i].end + 1; // exclusive
                    int copyHeight = copyEnd - srcY;

                    g.DrawImage(source,
                        new System.Drawing.Rectangle(0, dstY, W, copyHeight),
                        new System.Drawing.Rectangle(0, srcY, W, copyHeight),
                        System.Drawing.GraphicsUnit.Pixel);

                    dstY += copyHeight;
                    srcY = copyEnd;

                    if (i < lines.Count - 1)
                    {
                        int existingGap = lines[i + 1].start - lines[i].end - 1;
                        if (existingGap < targetGap)
                            dstY += targetGap - existingGap;
                    }
                }

                // 마지막 줄 이후 남은 영역도 복사
                if (srcY < H)
                {
                    int remain = H - srcY;
                    g.DrawImage(source,
                        new System.Drawing.Rectangle(0, dstY, W, remain),
                        new System.Drawing.Rectangle(0, srcY, W, remain),
                        System.Drawing.GraphicsUnit.Pixel);
                }
            }

            return output;
        }

        public string GetCurrentLanguage()
        {
            return _ocrEngine?.RecognizerLanguage.DisplayName ?? "Unknown";
        }
    }
}
