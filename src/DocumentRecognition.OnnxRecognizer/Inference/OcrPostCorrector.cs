using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DocumentRecognition.OnnxRecognizer
{
    /// <summary>
    /// Инференс модели посткоррекции OCR (Lightweight Char-Transformer: encoder + decoder с KV-кэшем
    /// в едином ONNX-графе с внутренним Loop-декодером).
    /// </summary>
    /// <remarks>
    /// В каталоге модели должны лежать <c>onnx_meta.json</c> (словарь и конфигурация) и
    /// ONNX-файл, имя которого указано в метаданных (сейчас <c>ocr_postcorrection_v6.onnx</c>).
    /// Инференс выполняется на CPU; декодер и greedy-цикл находятся внутри ONNX-графа.
    /// </remarks>
    public sealed class OcrPostCorrector : IInferenceEngine, IDisposable
    {
        private const string MetaFileName = "onnx_meta.json";
        private const string DefaultModelFileName = "ocr_postcorrection_v6.onnx";

        private static readonly Regex NumberDegreeRegex = new Regex(@"^(\d{1,2})°\s+", RegexOptions.Compiled);
        private static readonly Regex DegreeCRegex = new Regex(@"°\s*[СC]", RegexOptions.Compiled);
        private static readonly Regex NumberDegreeCRegex = new Regex(@"(\d)°C", RegexOptions.Compiled);
        private static readonly Regex PlusMinusRegex = new Regex(@"(\d)\s*±\s*(\d)", RegexOptions.Compiled);
        private static readonly Regex DoOtRegex = new Regex(@"(?<![А-Яа-яЁё])(до|от)(\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NumberWordRegex = new Regex(@"^(\d{1,2})([А-ЯЁ][а-яё]{2,})", RegexOptions.Compiled);
        private static readonly Regex AbbrevAfterLowerRegex = new Regex(@"([а-яё])(ОСТ|ГОСТ|ТУ|ТТ|КПТВ|ЕСКД)(?![а-яё])", RegexOptions.Compiled);
        private static readonly Regex AbbrevAfterDigitRegex = new Regex(@"([0-9])(ТУ|ГОСТ|ОСТ)(?=\s+\d)", RegexOptions.Compiled);
        private static readonly Regex TuCodeRegex = new Regex(@"(?<![А-Яа-яЁё])ТУ\s*(\d{2})(\d{6})(?=-)", RegexOptions.Compiled);
        private static readonly Regex RaRegex = new Regex(@"(?<![A-Za-zА-Яа-яЁё])R[аa]", RegexOptions.Compiled);
        private static readonly Regex RkRegex = new Regex(@"(?<![A-Za-zА-Яа-яЁё])R[КKк](\d)", RegexOptions.Compiled);
        private static readonly Regex TtRegex = new Regex(@"(?<![A-Za-zА-Яа-яЁё])TT(?![A-Za-zА-Яа-яЁё])", RegexOptions.Compiled);
        private static readonly Regex PosRegex = new Regex(@"(?<![A-Za-zА-Яа-яЁё])ПОс(?![A-Za-zА-Яа-яЁё])", RegexOptions.Compiled);
        private static readonly Regex DigitLetterDigitRegex = new Regex(@"(?<=\d)([а-яё])(?=\d)", RegexOptions.Compiled);
        private static readonly Regex WhitespaceRegex = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex DesignationRegex = new Regex(@"\.\d{3,}", RegexOptions.Compiled);

        private readonly string _modelDirectory;
        private readonly int _threads;
        private readonly Lazy<ModelState> _state;

        public OcrPostCorrector(string modelDirectory, int threads = 0)
        {
            if (string.IsNullOrWhiteSpace(modelDirectory))
                throw new ArgumentException("Не задан каталог модели посткоррекции.", nameof(modelDirectory));

            _modelDirectory = modelDirectory;
            _threads = threads;
            _state = new Lazy<ModelState>(CreateState, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public string ModelDirectory => _modelDirectory;

        /// <inheritdoc />
        public bool IsInitialized => _state.IsValueCreated;

        /// <summary>
        /// Проверяет наличие обязательных файлов модели в каталоге.
        /// Имя ONNX-файла берётся из <c>onnx_meta.json</c>, поэтому поддерживаются разные версии модели.
        /// </summary>
        public static bool IsModelAvailable(string modelDirectory)
        {
            if (string.IsNullOrWhiteSpace(modelDirectory))
                return false;

            string metaPath = Path.Combine(modelDirectory, MetaFileName);
            if (!File.Exists(metaPath))
                return false;

            string modelFileName = ReadModelFileName(metaPath);
            if (string.IsNullOrWhiteSpace(modelFileName))
                return false;

            return File.Exists(Path.Combine(modelDirectory, modelFileName));
        }

        private static string ReadModelFileName(string metaPath)
        {
            try
            {
                using (FileStream stream = File.OpenRead(metaPath))
                using (JsonDocument doc = JsonDocument.Parse(stream))
                {
                    JsonElement root = doc.RootElement;

                    if (root.TryGetProperty("files", out JsonElement files) &&
                        files.TryGetProperty("single", out JsonElement single) &&
                        single.ValueKind == JsonValueKind.String)
                    {
                        return single.GetString();
                    }

                    return DefaultModelFileName;
                }
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <inheritdoc />
        public Task InitializeAsync()
        {
            if (_state.IsValueCreated)
                return Task.CompletedTask;

            return Task.Run(() => _state.Value);
        }

        /// <summary>
        /// Исправляет текст строки, распознанной OCR.
        /// Возвращает пустую строку для пустого входа.
        /// </summary>
        public string Correct(string text, int? maxNewTokens = null)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            ModelState state = _state.Value;

            long[] ids = Tokenize(state, text);
            string singleResult = DecodeSingle(state, ids, maxNewTokens);
            return GuardCorrection(text, ApplyDomainRules(singleResult));
        }

        /// <summary>
        /// Пакетная коррекция строк одним вызовом ONNX-модели посткоррекции (динамический batch).
        /// Размер пакета задаётся параметром <paramref name="batchSize"/>.
        /// </summary>
        public string[] CorrectBatch(IReadOnlyList<string> texts, int batchSize = 32, int? maxNewTokens = null)
        {
            if (texts == null)
                throw new ArgumentNullException(nameof(texts));

            var results = new string[texts.Count];
            if (texts.Count == 0)
                return results;

            ModelState state = _state.Value;
            int size = batchSize <= 0 ? 32 : batchSize;

            int limit = Math.Min(maxNewTokens ?? (state.MaxLen - 1), state.MaxLen - 1);
            if (limit < 0)
                limit = 0;

            for (int start = 0; start < texts.Count; start += size)
            {
                int end = Math.Min(start + size, texts.Count);
                var batchIndices = new List<int>();
                var batchIds = new List<long[]>();
                int maxWidth = 0;

                for (int i = start; i < end; i++)
                {
                    string text = texts[i];
                    if (string.IsNullOrEmpty(text))
                    {
                        results[i] = string.Empty;
                        continue;
                    }
                    long[] ids = Tokenize(state, text);
                    batchIndices.Add(i);
                    batchIds.Add(ids);
                    if (ids.Length > maxWidth)
                        maxWidth = ids.Length;
                }

                int batchCount = batchIds.Count;
                if (batchCount == 0)
                    continue;

                var srcTensor = new DenseTensor<long>(new[] { batchCount, maxWidth });
                for (int row = 0; row < batchCount; row++)
                {
                    long[] ids = batchIds[row];
                    for (int col = 0; col < maxWidth; col++)
                        srcTensor[row, col] = col < ids.Length ? ids[col] : state.PadId;
                }

                var maxTensor = new DenseTensor<long>(new[] { (long)limit }, Array.Empty<int>());
                NamedOnnxValue[] inputs =
                {
                    NamedOnnxValue.CreateFromTensor("src_ids", srcTensor),
                    NamedOnnxValue.CreateFromTensor("max_new_len", maxTensor),
                };

                using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> singleResult = state.Single.Run(inputs))
                {
                    DenseTensor<long> tokens = GetOutput(singleResult, "token_ids", 0).AsTensor<long>().ToDenseTensor();
                    DenseTensor<long> stepsTensor = GetOutput(singleResult, "steps", 1).AsTensor<long>().ToDenseTensor();
                    long steps = stepsTensor.GetValue(0);

                    int width = tokens.Dimensions.Length > 1 ? tokens.Dimensions[1] : (int)tokens.Length;
                    int count = (int)Math.Min(Math.Max(0L, steps), width);

                    for (int row = 0; row < batchCount; row++)
                    {
                        int originalIndex = batchIndices[row];
                        int offset = row * width;
                        var sb = new StringBuilder();
                        for (int i = 0; i < count; i++)
                        {
                            long token = tokens.GetValue(offset + i);
                            if (token == state.EosId)
                                break;
                            if (token != state.PadId && token != state.BosId && token != state.UnkId
                                && token >= 0 && token < state.Vocab.Length)
                            {
                                sb.Append(state.Vocab[(int)token]);
                            }
                        }

                        string corrected = ApplyDomainRules(sb.ToString());
                        results[originalIndex] = GuardCorrection(texts[originalIndex], corrected);
                    }
                }
            }

            return results;
        }

        private static string DecodeSingle(ModelState state, long[] ids, int? maxNewTokens)
        {
            int limit = Math.Min(maxNewTokens ?? (state.MaxLen - 1), state.MaxLen - 1);
            if (limit < 0)
                limit = 0;

            var srcTensor = new DenseTensor<long>(ids, new[] { 1, ids.Length });
            var maxTensor = new DenseTensor<long>(new[] { (long)limit }, Array.Empty<int>());

            NamedOnnxValue[] inputs =
            {
                NamedOnnxValue.CreateFromTensor("src_ids", srcTensor),
                NamedOnnxValue.CreateFromTensor("max_new_len", maxTensor),
            };

            using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> singleResult = state.Single.Run(inputs))
            {
                DenseTensor<long> tokens = GetOutput(singleResult, "token_ids", 0).AsTensor<long>().ToDenseTensor();
                DenseTensor<long> stepsTensor = GetOutput(singleResult, "steps", 1).AsTensor<long>().ToDenseTensor();
                long steps = stepsTensor.GetValue(0);

                int width = tokens.Dimensions.Length > 1 ? tokens.Dimensions[1] : (int)tokens.Length;
                int count = (int)Math.Min(Math.Max(0L, steps), width);

                var result = new StringBuilder();
                for (int i = 0; i < count; i++)
                {
                    long token = tokens.GetValue(i);
                    if (token == state.EosId)
                        break;

                    if (token != state.PadId && token != state.BosId && token != state.UnkId
                        && token >= 0 && token < state.Vocab.Length)
                    {
                        result.Append(state.Vocab[(int)token]);
                    }
                }

                return result.ToString();
            }
        }

        /// <summary>
        /// Детерминированные правила для типовых ошибок машиностроительной документации,
        /// которые модель может пропустить: знаки °, ±, °C, склейки аббревиатур и номеров пунктов,
        /// смешанная кириллица/латиница в обозначениях соединителей и позиций.
        /// </summary>
        private static string ApplyDomainRules(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            string s = text.Trim();
            s = NumberDegreeRegex.Replace(s, "$1 ");
            s = DegreeCRegex.Replace(s, "°C");
            s = NumberDegreeCRegex.Replace(s, "$1 °C");
            s = PlusMinusRegex.Replace(s, "$1±$2");
            s = DoOtRegex.Replace(s, "$1 $2");
            s = NumberWordRegex.Replace(s, "$1 $2");
            s = AbbrevAfterLowerRegex.Replace(s, "$1 $2");
            s = AbbrevAfterDigitRegex.Replace(s, "$1 $2");
            s = TuCodeRegex.Replace(s, "ТУ $1 $2");
            s = RaRegex.Replace(s, "Ra");
            s = RkRegex.Replace(s, "RK$1");
            s = TtRegex.Replace(s, "ТТ");
            s = PosRegex.Replace(s, "ПОС");

            s = s.Replace("ГОCТ", "ГОСТ")
                 .Replace("GОСТ", "ГОСТ")
                 .Replace("ГОCT", "ГОСТ")
                 .Replace("ГО5Т", "ГОСТ");

            s = DigitLetterDigitRegex.Replace(s, m =>
            {
                char ch = m.Groups[1].Value[0];
                return ch == 'х' || ch == 'x' ? m.Value : char.ToUpperInvariant(ch).ToString();
            });

            return WhitespaceRegex.Replace(s, " ").Trim();
        }

        /// <summary>
        /// Защита от деградации: модель должна исправлять локальные OCR-ошибки,
        /// а не переписывать строку целиком. Слишком далёкий результат
        /// отбрасывается в пользу исходной строки, номер пункта сохраняется.
        /// </summary>
        private static string GuardCorrection(string original, string corrected)
        {
            if (string.IsNullOrWhiteSpace(corrected))
                return original;

            corrected = corrected.Trim();
            if (corrected.Length == 0)
                return original;

            var prefixMatch = Regex.Match(original, @"^\s*(\d{1,2})[^\w\s]?\s+");
            if (prefixMatch.Success)
            {
                string number = prefixMatch.Groups[1].Value;
                if (!Regex.IsMatch(corrected, @"^" + number + @"(\D|$)"))
                    corrected = number + " " + corrected;
            }

            string originalTrimmed = original.TrimStart();
            if (originalTrimmed.Length > 0 && corrected.Length > 0
                && char.IsUpper(originalTrimmed[0]) && char.IsLower(corrected[0])
                && char.ToUpperInvariant(corrected[0]) == originalTrimmed[0])
            {
                corrected = char.ToUpperInvariant(corrected[0]) + corrected.Substring(1);
            }

            if (!original.Contains("\"\"") && corrected.Contains("\"\""))
                return original;

            foreach (Match designation in DesignationRegex.Matches(original))
            {
                if (!corrected.Contains(designation.Value))
                    return original;
            }

            int maxEdits = Math.Max(4, (int)Math.Ceiling(original.Length * 0.20));
            if (LevenshteinDistance(original, corrected) > maxEdits)
                return original;

            if (corrected.Length > original.Length * 1.25 + 2 || corrected.Length < original.Length * 0.75 - 2)
                return original;

            return corrected;
        }

        private static int LevenshteinDistance(string a, string b)
        {
            if (a.Length < b.Length)
            {
                string tmp = a;
                a = b;
                b = tmp;
            }

            if (b.Length == 0)
                return a.Length;

            int[] previous = new int[b.Length + 1];
            int[] current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++)
                previous[j] = j;

            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(
                        Math.Min(previous[j] + 1, current[j - 1] + 1),
                        previous[j - 1] + cost);
                }
                int[] swap = previous;
                previous = current;
                current = swap;
            }

            return previous[b.Length];
        }

        public void Dispose()
        {
            if (_state.IsValueCreated)
                _state.Value.Dispose();
        }

        private ModelState CreateState()
        {
            string metaPath = Path.Combine(_modelDirectory, MetaFileName);

            if (!File.Exists(metaPath))
                throw new FileNotFoundException("Не найден файл метаданных модели посткоррекции: " + metaPath, metaPath);

            JsonDocument doc = null;

            try
            {
                doc = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                JsonElement root = doc.RootElement;

                var vocab = new List<string>();
                foreach (JsonElement element in root.GetProperty("vocab").EnumerateArray())
                    vocab.Add(element.GetString() ?? string.Empty);

                var special = new Dictionary<string, int>();
                int specialIndex = 0;
                foreach (JsonElement element in root.GetProperty("special_tokens").EnumerateArray())
                    special[element.GetString() ?? string.Empty] = specialIndex++;

                var charToId = new Dictionary<char, int>();
                for (int i = 0; i < vocab.Count; i++)
                {
                    if (vocab[i].Length == 1)
                        charToId[vocab[i][0]] = i;
                }

                string singleModel = DefaultModelFileName;

                JsonElement files;
                if (root.TryGetProperty("files", out files))
                {
                    JsonElement file;
                    if (files.TryGetProperty("single", out file))
                        singleModel = file.GetString() ?? singleModel;
                }

                string singlePath = Path.Combine(_modelDirectory, singleModel);
                if (!File.Exists(singlePath))
                    throw new FileNotFoundException("Не найден единый файл модели посткоррекции: " + singlePath, singlePath);

                InferenceSession single = OnnxSessionFactory.Create(
                    singlePath,
                    nameof(OcrPostCorrector) + ".Single",
                    InferenceExecutionProvider.Cpu,
                    _threads,
                    GraphOptimizationLevel.ORT_ENABLE_ALL);

                return new ModelState
                {
                    Single = single,
                    Vocab = vocab.ToArray(),
                    CharToId = charToId,
                    PadId = GetSpecialId(special, "<pad>", 0),
                    BosId = GetSpecialId(special, "<bos>", 1),
                    EosId = GetSpecialId(special, "<eos>", 2),
                    UnkId = GetSpecialId(special, "<unk>", 3),
                    MaxLen = root.TryGetProperty("max_len", out JsonElement maxLen) ? maxLen.GetInt32() : 200
                };
            }
            finally
            {
                if (doc != null)
                    doc.Dispose();
            }
        }

        private static int GetSpecialId(Dictionary<string, int> special, string token, int fallback)
        {
            int id;
            return special.TryGetValue(token, out id) ? id : fallback;
        }

        private static long[] Tokenize(ModelState state, string text)
        {
            int limit = Math.Max(0, state.MaxLen - 1);
            var ids = new List<long>(Math.Min(text.Length, limit) + 1);

            for (int i = 0; i < text.Length && i < limit; i++)
            {
                int id;
                ids.Add(state.CharToId.TryGetValue(text[i], out id) ? id : state.UnkId);
            }

            ids.Add(state.EosId);
            return ids.ToArray();
        }

        private static DisposableNamedOnnxValue GetOutput(
            IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs,
            string name,
            int fallbackIndex)
        {
            foreach (DisposableNamedOnnxValue output in outputs)
            {
                if (output.Name == name)
                    return output;
            }

            return outputs[fallbackIndex];
        }

        private sealed class ModelState : IDisposable
        {
            public InferenceSession Single { get; set; }
            public string[] Vocab { get; set; }
            public Dictionary<char, int> CharToId { get; set; }
            public int PadId { get; set; }
            public int BosId { get; set; }
            public int EosId { get; set; }
            public int UnkId { get; set; }
            public int MaxLen { get; set; }

            public void Dispose()
            {
                if (Single != null)
                    Single.Dispose();
            }
        }
    }
}
