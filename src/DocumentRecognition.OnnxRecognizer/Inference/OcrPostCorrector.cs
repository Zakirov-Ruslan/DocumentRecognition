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
    /// Инференс модели посткоррекции OCR (Lightweight Char-Transformer: encoder + decoder с KV-кэшем).
    /// </summary>
    /// <remarks>
    /// В каталоге модели должны лежать <c>onnx_meta.json</c> (словарь и конфигурация),
    /// <c>encoder.onnx</c> и <c>decoder.onnx</c> (имена файлов читаются из метаданных).
    /// Декодирование авторегрессивное (greedy), поэтому сессии создаются на CPU:
    /// DirectML ненадёжно работает с динамическими KV-кэшами нулевого размера.
    /// </remarks>
    public sealed class OcrPostCorrector : IInferenceEngine, IDisposable
    {
        private const string MetaFileName = "onnx_meta.json";
        private const string DefaultEncoderFileName = "encoder.onnx";
        private const string DefaultDecoderFileName = "decoder.onnx";

        private static readonly Regex NumberDegreeRegex = new Regex(@"^(\d{1,2})°\s+", RegexOptions.Compiled);
        private static readonly Regex DegreeCRegex = new Regex(@"°\s*[СC]", RegexOptions.Compiled);
        private static readonly Regex NumberDegreeCRegex = new Regex(@"(\d)°C", RegexOptions.Compiled);
        private static readonly Regex PlusMinusRegex = new Regex(@"(\d)\s*±\s*(\d)", RegexOptions.Compiled);
        private static readonly Regex DoOtRegex = new Regex(@"(?<![А-Яа-яЁё])(до|от)(\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NumberWordRegex = new Regex(@"^(\d{1,2})([А-ЯЁ][а-яё]{2,})", RegexOptions.Compiled);
        private static readonly Regex AbbrevAfterLowerRegex = new Regex(@"([а-яё])(ОСТ|ГОСТ|ТУ|ТТ|КПТВ|ЕСКД)(?![а-яё])", RegexOptions.Compiled);
        private static readonly Regex AbbrevAfterDigitRegex = new Regex(@"([0-9а-яё])(ТУ|ГОСТ|ОСТ)(?![а-яё])", RegexOptions.Compiled);
        private static readonly Regex TuCodeRegex = new Regex(@"(?<![А-Яа-яЁё])ТУ\s*(\d{2})(\d{6})(?=-)", RegexOptions.Compiled);
        private static readonly Regex RaRegex = new Regex(@"(?<![A-Za-zА-Яа-яЁё])R[аa]", RegexOptions.Compiled);
        private static readonly Regex RkRegex = new Regex(@"(?<![A-Za-zА-Яа-яЁё])R[КKк](\d)", RegexOptions.Compiled);
        private static readonly Regex ConnectorRegex = new Regex(@"(?<![0-9A-Za-zА-Яа-яЁё])([Хх])[РрТт]?(\d+)", RegexOptions.Compiled);
        private static readonly Regex TtRegex = new Regex(@"(?<![A-Za-zА-Яа-яЁё])TT(?![A-Za-zА-Яа-яЁё])", RegexOptions.Compiled);
        private static readonly Regex PosRegex = new Regex(@"(?<![A-Za-zА-Яа-яЁё])ПОс(?![A-Za-zА-Яа-яЁё])", RegexOptions.Compiled);
        private static readonly Regex DigitLetterDigitRegex = new Regex(@"(?<=\d)([а-яё])(?=\d)", RegexOptions.Compiled);
        private static readonly Regex PunctuationRegex = new Regex(@"([.,])([А-Яа-яЁё])", RegexOptions.Compiled);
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
        /// </summary>
        public static bool IsModelAvailable(string modelDirectory)
        {
            if (string.IsNullOrWhiteSpace(modelDirectory))
                return false;

            return File.Exists(Path.Combine(modelDirectory, MetaFileName))
                && File.Exists(Path.Combine(modelDirectory, DefaultEncoderFileName))
                && File.Exists(Path.Combine(modelDirectory, DefaultDecoderFileName));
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
            var srcTensor = new DenseTensor<long>(ids, new[] { 1, ids.Length });

            DenseTensor<float> crossK;
            DenseTensor<float> crossV;

            using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> encoderResult = state.Encoder.Run(
                new[] { NamedOnnxValue.CreateFromTensor("src_ids", srcTensor) }))
            {
                crossK = ToDenseTensor(GetOutput(encoderResult, "cross_k", 0).AsTensor<float>());
                crossV = ToDenseTensor(GetOutput(encoderResult, "cross_v", 1).AsTensor<float>());
            }

            var maskData = new bool[ids.Length];
            for (int i = 0; i < ids.Length; i++)
                maskData[i] = ids[i] == state.PadId;

            var maskTensor = new DenseTensor<bool>(maskData, new[] { 1, ids.Length });

            int[] pastDims = new[] { state.NumLayers, 1, state.NumHeads, 0, state.HeadDim };
            var pastK = new DenseTensor<float>(new float[0], pastDims);
            var pastV = new DenseTensor<float>(new float[0], pastDims);

            long token = state.BosId;
            long position = 0;
            int limit = Math.Min(maxNewTokens ?? (state.MaxLen - 1), state.MaxLen - 1);
            int vocabSize = state.Vocab.Length;

            var result = new StringBuilder();

            for (int step = 0; step < limit; step++)
            {
                var tokenTensor = new DenseTensor<long>(new[] { token }, new[] { 1, 1 });
                var positionTensor = new DenseTensor<long>(new[] { position }, new[] { 1, 1 });

                NamedOnnxValue[] inputs =
                {
                    NamedOnnxValue.CreateFromTensor("token_ids", tokenTensor),
                    NamedOnnxValue.CreateFromTensor("positions", positionTensor),
                    NamedOnnxValue.CreateFromTensor("memory_key_padding_mask", maskTensor),
                    NamedOnnxValue.CreateFromTensor("cross_k", crossK),
                    NamedOnnxValue.CreateFromTensor("cross_v", crossV),
                    NamedOnnxValue.CreateFromTensor("past_k", pastK),
                    NamedOnnxValue.CreateFromTensor("past_v", pastV),
                };

                using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> decoderResult = state.Decoder.Run(inputs))
                {
                    Tensor<float> logits = GetOutput(decoderResult, "logits", 0).AsTensor<float>();
                    Tensor<float> nextPastK = GetOutput(decoderResult, "past_k_out", 1).AsTensor<float>();
                    Tensor<float> nextPastV = GetOutput(decoderResult, "past_v_out", 2).AsTensor<float>();

                    int nextId = ArgMaxLastStep(logits, vocabSize);

                    if (nextId == state.EosId)
                        break;

                    if (nextId != state.PadId && nextId != state.BosId && nextId != state.UnkId
                        && nextId >= 0 && nextId < vocabSize)
                    {
                        result.Append(state.Vocab[nextId]);
                    }

                    token = nextId;
                    position++;

                    pastK = ToDenseTensor(nextPastK);
                    pastV = ToDenseTensor(nextPastV);
                }
            }

            string corrected = ApplyDomainRules(result.ToString());
            return GuardCorrection(text, corrected);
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
            s = ConnectorRegex.Replace(s, NormalizeConnector);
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

            s = PunctuationRegex.Replace(s, m =>
            {
                if (m.Groups[1].Value == ".")
                {
                    int index = m.Index;
                    if (index >= 1 && IsCyrillicLetter(s[index - 1]) && (index < 2 || !IsCyrillicLetter(s[index - 2])))
                        return m.Value;
                }

                return m.Groups[1].Value + " " + m.Groups[2].Value;
            });

            return WhitespaceRegex.Replace(s, " ").Trim();
        }

        private static bool IsCyrillicLetter(char ch)
        {
            return (ch >= 'А' && ch <= 'я') || ch == 'Ё' || ch == 'ё';
        }

        private static string NormalizeConnector(Match match)
        {
            string value = match.Value;
            var builder = new StringBuilder(value.Length);

            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case 'Х':
                    case 'х':
                        builder.Append('X');
                        break;
                    case 'Р':
                    case 'р':
                        builder.Append('P');
                        break;
                    case 'Т':
                    case 'т':
                        builder.Append('T');
                        break;
                    default:
                        builder.Append(ch);
                        break;
                }
            }

            return builder.ToString();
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

                JsonElement modelConfig = root.GetProperty("model_config");
                int numLayers = modelConfig.GetProperty("num_layers").GetInt32();
                int numHeads = modelConfig.GetProperty("nhead").GetInt32();
                int dModel = modelConfig.GetProperty("d_model").GetInt32();

                string encoderModel = DefaultEncoderFileName;
                string decoderModel = DefaultDecoderFileName;

                JsonElement files;
                if (root.TryGetProperty("files", out files))
                {
                    JsonElement file;
                    if (files.TryGetProperty("encoder", out file))
                        encoderModel = file.GetString() ?? encoderModel;
                    if (files.TryGetProperty("decoder", out file))
                        decoderModel = file.GetString() ?? decoderModel;
                }

                InferenceSession encoder = OnnxSessionFactory.Create(
                    Path.Combine(_modelDirectory, encoderModel),
                    nameof(OcrPostCorrector) + ".Encoder",
                    InferenceExecutionProvider.Cpu,
                    _threads,
                    GraphOptimizationLevel.ORT_ENABLE_ALL);

                InferenceSession decoder;

                try
                {
                    decoder = OnnxSessionFactory.Create(
                        Path.Combine(_modelDirectory, decoderModel),
                        nameof(OcrPostCorrector) + ".Decoder",
                        InferenceExecutionProvider.Cpu,
                        _threads,
                        GraphOptimizationLevel.ORT_ENABLE_ALL);
                }
                catch
                {
                    encoder.Dispose();
                    throw;
                }

                return new ModelState
                {
                    Encoder = encoder,
                    Decoder = decoder,
                    Vocab = vocab.ToArray(),
                    CharToId = charToId,
                    PadId = GetSpecialId(special, "<pad>", 0),
                    BosId = GetSpecialId(special, "<bos>", 1),
                    EosId = GetSpecialId(special, "<eos>", 2),
                    UnkId = GetSpecialId(special, "<unk>", 3),
                    MaxLen = root.TryGetProperty("max_len", out JsonElement maxLen) ? maxLen.GetInt32() : 200,
                    NumLayers = numLayers,
                    NumHeads = numHeads,
                    HeadDim = dModel / numHeads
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

        private static int ArgMaxLastStep(Tensor<float> logits, int vocabSize)
        {
            // logits имеет форму [1, tgt_len, vocab]; нужен последний временной шаг.
            DenseTensor<float> dense = logits.ToDenseTensor();
            int dataLength = (int)dense.Length;
            int tgtLength = dataLength / vocabSize;
            int offset = (tgtLength - 1) * vocabSize;

            int bestId = 0;
            float bestValue = float.NegativeInfinity;

            for (int v = 0; v < vocabSize; v++)
            {
                float value = dense.GetValue(offset + v);
                if (value > bestValue)
                {
                    bestValue = value;
                    bestId = v;
                }
            }

            return bestId;
        }

        private static DenseTensor<float> ToDenseTensor(Tensor<float> tensor)
        {
            DenseTensor<float> source = tensor.ToDenseTensor();
            var dimensions = source.Dimensions;
            var shape = new int[dimensions.Length];

            for (int i = 0; i < dimensions.Length; i++)
                shape[i] = dimensions[i];

            int length = (int)source.Length;
            var data = new float[length];

            for (int i = 0; i < length; i++)
                data[i] = source.GetValue(i);

            return new DenseTensor<float>(data, shape);
        }

        private sealed class ModelState : IDisposable
        {
            public InferenceSession Encoder { get; set; }
            public InferenceSession Decoder { get; set; }
            public string[] Vocab { get; set; }
            public Dictionary<char, int> CharToId { get; set; }
            public int PadId { get; set; }
            public int BosId { get; set; }
            public int EosId { get; set; }
            public int UnkId { get; set; }
            public int MaxLen { get; set; }
            public int NumLayers { get; set; }
            public int NumHeads { get; set; }
            public int HeadDim { get; set; }

            public void Dispose()
            {
                Encoder.Dispose();
                Decoder.Dispose();
            }
        }
    }
}
