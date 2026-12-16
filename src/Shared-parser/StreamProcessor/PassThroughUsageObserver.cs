using System.Collections.Immutable;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SharedParser.Tokenomics.LLM.Models;
using SharedParser.Tokenomics.LLM.Usage;

namespace SimpleL7Proxy.StreamProcessor;

/// <summary>
/// Observes provider usage counts in a pass-through response without changing, delaying, or buffering its bytes.
/// Each chunk is written to the destination before it is scanned, and the scanner keeps a fixed amount of state
/// regardless of body size: it retains usage metadata and, only on request, a bounded envelope model label.
/// </summary>
/// <remarks>
/// A JSON body reports usage only when its whole top-level value is well formed. An event stream reports usage
/// only from a final usage record: an OpenAI-style chunk followed by <c>[DONE]</c>, an Anthropic-style
/// <c>message_delta</c>, or a terminal Responses event. Anything else, including a stream that ends early, stays unknown.
/// Anthropic Messages bodies are normalized with the Anthropic rules even without a model label, and usage that carries
/// cache counters the selected rules would ignore stays unknown rather than undercounted.
/// </remarks>
public sealed class PassThroughUsageObserver
{
    internal const int MaxDepth = 64;
    internal const int MaxNameBytes = 64;
    internal const int MaxValueBytes = 32;
    internal const int MaxFields = 32;

    private static readonly UsageProvider[] Providers = Enum.GetValues<UsageProvider>();

    private readonly bool _serverSentEvents;
    private readonly JsonUsageScanner _scanner;
    private readonly bool _observeModel;
    private string? _streamModel;
    private ModelLocation _streamModelLocation;
    private bool _chatModelPending;
    private bool _modelConfirmed;
    private bool _modelInvalid;
    private readonly Dictionary<string, string> _streamUsage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _chunkUsage = new(StringComparer.OrdinalIgnoreCase);
    private readonly byte[] _payloadHead = new byte[6];
    private SseLine _line;
    private int _prefixLength;
    private int _payloadSignificantBytes;
    private bool _eventHasData;
    private bool _skipLineFeed;
    private bool _finalUsage;
    private bool _anthropicEvents;
    private bool _completed;
    private bool _failed;

    private PassThroughUsageObserver(bool serverSentEvents, bool observeModel)
    {
        _serverSentEvents = serverSentEvents;
        _observeModel = observeModel;
        _scanner = new JsonUsageScanner(observeModel, serverSentEvents);
    }

    private enum ModelLocation : byte { None, Root, Response, Message }

    private enum SseLine : byte
    {
        Start,
        Field,
        DataStart,
        Data,
        Ignore
    }

    private static ReadOnlySpan<byte> DataField => "data:"u8;

    /// <summary>Gets whether the observed response is an event stream rather than a single JSON value.</summary>
    public bool IsServerSentEvents => _serverSentEvents;

    /// <summary>Untrusted envelope spelling, available only after a complete copy. Map it before export.</summary>
    public string? ResponseModel {
        get {
            if (!_completed || _failed || _modelInvalid || _scanner.ModelInvalid) return null;
            if (!_serverSentEvents) return _scanner.Model;
            return _finalUsage && _modelConfirmed ? _streamModel : null;
        }
    }

    /// <summary>
    /// Creates an observer for an unencoded JSON or event-stream response, or returns <see langword="null"/> for any
    /// other content so that it is never observed.
    /// </summary>
    public static PassThroughUsageObserver? Create(HttpContentHeaders? headers) => Create(headers, observeModel: false);

    /// <summary>Optionally observes the envelope model alongside usage without changing usage normalization.</summary>
    public static PassThroughUsageObserver? Create(HttpContentHeaders? headers, bool observeModel)
    {
        if (headers is null || headers.ContentEncoding.Count > 0)
        {
            return null;
        }

        var mediaType = headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            return new PassThroughUsageObserver(serverSentEvents: true, observeModel);
        }

        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true
            ? new PassThroughUsageObserver(serverSentEvents: false, observeModel)
            : null;
    }

    /// <summary>
    /// Returns a write-only stream that forwards every write to <paramref name="destination"/> first and then observes
    /// the written bytes. Flushes pass through unchanged and disposing the wrapper does not dispose the destination.
    /// </summary>
    public Stream Wrap(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return new ObservingStream(destination, this);
    }

    /// <summary>Scans bytes that have already been written. Never throws; any failure leaves usage unknown.</summary>
    public void Observe(ReadOnlySpan<byte> bytes)
    {
        if (_failed || _completed || bytes.IsEmpty)
        {
            return;
        }

        try
        {
            if (_serverSentEvents)
            {
                ConsumeEvents(bytes);
            }
            else
            {
                _scanner.Consume(bytes);
                _failed = _scanner.IsFailed;
            }
        }
        catch (Exception)
        {
            _failed = true;
        }
    }

    /// <summary>Marks the response as fully copied. Usage is never reported for a copy that did not complete.</summary>
    public void Complete()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        if (_failed)
        {
            return;
        }

        try
        {
            if (_serverSentEvents)
            {
                if (_line != SseLine.Start)
                {
                    EndLine();
                }
                DispatchEvent();
            }
            else if (!_scanner.IsDone)
            {
                _failed = true;
            }
        }
        catch (Exception)
        {
            _failed = true;
        }
    }

    /// <summary>
    /// Normalizes the observed counts with the existing usage rules. Missing, partial, or invalid usage is unavailable,
    /// never zero; a measured zero is reported as zero.
    /// </summary>
    public LLMStats GetUsage(string? model)
    {
        if (!_completed || _failed)
        {
            return new LLMStats();
        }

        var fields = _serverSentEvents
            ? _finalUsage ? _streamUsage : null
            : _scanner.Fields;
        if (fields is not { Count: > 0 })
        {
            return new LLMStats();
        }

        var anthropicMessages = _serverSentEvents
            ? _anthropicEvents
            : string.Equals(_scanner.RootType, "message", StringComparison.Ordinal);
        return NormalizeUsage(model, fields, anthropicMessages);
    }

    internal static LLMStats NormalizeUsage(string? model, Dictionary<string, string> fields, bool anthropicMessages)
    {
        var usage = LLMHandler.PopulateUsage(model ?? string.Empty, fields);
        if (usage.UsageAvailable && anthropicMessages && usage.Provider != UsageProvider.Anthropic)
        {
            // The wire format, not the model label, decides how Anthropic cache counters add to input.
            usage = LLMHandler.PopulateUsage(UsageProvider.Anthropic, fields);
        }

        return usage.UsageAvailable && HasUnreadCacheCounter(usage.Provider, fields)
            ? new LLMStats()
            : usage;
    }

    private static bool HasUnreadCacheCounter(UsageProvider provider, Dictionary<string, string> fields)
    {
        if (!ModelMap.TryGetUsageFields(provider, out var selected))
        {
            return true;
        }

        foreach (var field in fields.Keys)
        {
            if (ReadsField(selected.CachedTokens, field) || ReadsField(selected.CacheCreationTokens, field))
            {
                continue;
            }

            foreach (var other in Providers)
            {
                if (ModelMap.TryGetUsageFields(other, out var map) &&
                    (ReadsField(map.CachedTokens, field) || ReadsField(map.CacheCreationTokens, field)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ReadsField(ImmutableArray<string> paths, string field)
    {
        foreach (var path in paths)
        {
            if (field.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                field.Length > path.Length &&
                field.EndsWith(path, StringComparison.OrdinalIgnoreCase) &&
                field[field.Length - path.Length - 1] == '.')
            {
                return true;
            }
        }

        return false;
    }

    private void ConsumeEvents(ReadOnlySpan<byte> bytes)
    {
        var index = 0;
        while (index < bytes.Length && !_failed)
        {
            var value = bytes[index];
            if (_skipLineFeed)
            {
                _skipLineFeed = false;
                if (value == (byte)'\n')
                {
                    index++;
                    continue;
                }
            }

            if (value is (byte)'\r' or (byte)'\n')
            {
                EndLine();
                _skipLineFeed = value == (byte)'\r';
                index++;
                continue;
            }

            switch (_line)
            {
                case SseLine.Start:
                    _line = value == DataField[0] ? SseLine.Field : SseLine.Ignore;
                    _prefixLength = 1;
                    index++;
                    break;

                case SseLine.Field:
                    if (value == DataField[_prefixLength])
                    {
                        if (++_prefixLength == DataField.Length)
                        {
                            BeginData();
                            _line = SseLine.DataStart;
                        }
                    }
                    else
                    {
                        _line = SseLine.Ignore;
                    }
                    index++;
                    break;

                case SseLine.DataStart:
                    _line = SseLine.Data;
                    if (value == (byte)' ')
                    {
                        index++;
                    }
                    break;

                case SseLine.Data:
                {
                    var remaining = bytes[index..];
                    var end = remaining.IndexOfAny((byte)'\r', (byte)'\n');
                    var data = end < 0 ? remaining : remaining[..end];
                    FeedPayload(data);
                    index += data.Length;
                    break;
                }

                default:
                {
                    var end = bytes[index..].IndexOfAny((byte)'\r', (byte)'\n');
                    index = end < 0 ? bytes.Length : index + end;
                    break;
                }
            }
        }
    }

    private void EndLine()
    {
        var line = _line;
        _line = SseLine.Start;
        if (line == SseLine.Start)
        {
            DispatchEvent();
        }
        else if (line == SseLine.Field && _prefixLength == DataField.Length - 1)
        {
            // A bare "data" field is an empty data line.
            BeginData();
        }
    }

    private void BeginData()
    {
        if (_eventHasData)
        {
            FeedPayload("\n"u8);
        }
        _eventHasData = true;
    }

    private void FeedPayload(ReadOnlySpan<byte> data)
    {
        for (var index = 0; index < data.Length && _payloadSignificantBytes <= _payloadHead.Length; index++)
        {
            if (JsonUsageScanner.IsWhitespace(data[index]))
            {
                continue;
            }

            if (_payloadSignificantBytes < _payloadHead.Length)
            {
                _payloadHead[_payloadSignificantBytes] = data[index];
            }
            _payloadSignificantBytes++;
        }

        _scanner.Consume(data);
    }

    private void DispatchEvent()
    {
        if (!_eventHasData)
        {
            return;
        }

        try
        {
            if (_payloadSignificantBytes == 0)
            {
                return;
            }

            if (_payloadSignificantBytes == _payloadHead.Length && _payloadHead.AsSpan().SequenceEqual("[DONE]"u8))
            {
                if (_chatModelPending) _modelConfirmed = true;
                AcceptChunkUsage();
            }
            else if (_scanner.IsDone)
            {
                ApplyEvent();
            }
            else
            {
                _failed = true;
            }
        }
        finally
        {
            _eventHasData = false;
            _payloadSignificantBytes = 0;
            _scanner.Reset();
        }
    }

    private void ApplyEvent()
    {
        if (_observeModel) ObserveEventModel();
        switch (_scanner.RootType)
        {
            case "message_start":
                // The opening output count is provisional; only message_delta carries the final one.
                _anthropicEvents = true;
                Accept("message.usage.", "message.usage.output_tokens", finalPath: null);
                break;

            case "message_delta":
                _anthropicEvents = true;
                _finalUsage |= Accept("usage.", excludedPath: null, finalPath: "usage.output_tokens");
                break;

            case "response.completed":
            case "response.incomplete":
            case "response.failed":
                _finalUsage |= Accept("response.usage.", excludedPath: null, finalPath: "response.usage.output_tokens");
                break;

            case null:
                foreach (var (path, value) in _scanner.Fields)
                {
                    if (path.StartsWith("usage.", StringComparison.OrdinalIgnoreCase) && !StoreMaximum(_chunkUsage, path, value))
                    {
                        _failed = true;
                    }
                }
                break;
        }
    }

    private void ObserveEventModel() {
        var messageStop = _streamModelLocation == ModelLocation.Message && _scanner.RootType == "message_stop";
        if (_scanner.ModelInvalid || (_modelConfirmed && !messageStop)) {
            _modelInvalid = true;
            return;
        }

        // A provisional spelling may disqualify a conflicting final record, but cannot authorize an estimate.
        if (_scanner.Model is { } model) {
            if ((_streamModel != null && (_streamModel != model || _streamModelLocation != _scanner.Location)) ||
                (_scanner.Location == ModelLocation.Message && _scanner.RootType != "message_start"))
                _modelInvalid = true;
            _streamModel = model;
            _streamModelLocation = _scanner.Location;
        }
        _chatModelPending = false;
        switch (_scanner.RootType) {
            case "message_delta":
                _modelConfirmed = _streamModelLocation == ModelLocation.Message && _scanner.Fields.ContainsKey("usage.output_tokens");
                break;
            case "response.completed":
                _modelConfirmed = _scanner.Location == ModelLocation.Response && _scanner.Fields.ContainsKey("response.usage.output_tokens");
                break;
            case null when _scanner.Fields.Count != 0:
                _chatModelPending = _scanner.Location == ModelLocation.Root &&
                    (_scanner.Fields.ContainsKey("usage.completion_tokens") || _scanner.Fields.ContainsKey("usage.output_tokens"));
                break;
        }
    }

    private bool Accept(string prefix, string? excludedPath, string? finalPath)
    {
        var final = false;
        foreach (var (path, value) in _scanner.Fields)
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, excludedPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!StoreMaximum(_streamUsage, path, value))
            {
                _failed = true;
                return false;
            }

            final |= string.Equals(path, finalPath, StringComparison.OrdinalIgnoreCase);
        }

        return final;
    }

    private void AcceptChunkUsage()
    {
        if (_chunkUsage.Count == 0)
        {
            return;
        }

        foreach (var (path, value) in _chunkUsage)
        {
            if (!StoreMaximum(_streamUsage, path, value))
            {
                _failed = true;
                return;
            }
        }

        _chunkUsage.Clear();
        _finalUsage = true;
    }

    internal static bool StoreMaximum(Dictionary<string, string> fields, string path, string value)
    {
        if (fields.TryGetValue(path, out var existing))
        {
            fields[path] =
                long.TryParse(existing, NumberStyles.Integer, CultureInfo.InvariantCulture, out var current) &&
                long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var next)
                    ? Math.Max(current, next).ToString(CultureInfo.InvariantCulture)
                    : value;
            return true;
        }

        if (fields.Count >= MaxFields)
        {
            return false;
        }

        fields[path] = value;
        return true;
    }

    /// <summary>
    /// Structural JSON scanner for usage scalars, the root <c>type</c> and optional envelope model and status.
    /// Strings outside those positions are skipped without being copied.
    /// </summary>
    private sealed class JsonUsageScanner(bool observeModel, bool serverSentEvents)
    {
        private static readonly byte[] TrueLiteral = "true"u8.ToArray();
        private static readonly byte[] FalseLiteral = "false"u8.ToArray();
        private static readonly byte[] NullLiteral = "null"u8.ToArray();

        private readonly byte[] _path = new byte[MaxDepth * (MaxNameBytes + 1)];
        private readonly int[] _pathLengths = new int[MaxDepth];
        private readonly bool[] _objects = new bool[MaxDepth];
        private readonly bool[] _usageContainers = new bool[MaxDepth];
        private readonly byte[] _key = new byte[MaxNameBytes];
        private readonly byte[] _value = new byte[observeModel ? MaxNameBytes : MaxValueBytes];
        private byte[] _literal = TrueLiteral;
        private JsonState _state;
        private int _depth;
        private int _pathLength;
        private int _usageDepth;
        private int _keyLength;
        private int _valueLength;
        private int _literalIndex;
        private int _unicodeDigits;
        private bool _keyOpaque;
        private bool _valueInvalid;
        private bool _escaped;
        private bool _captureUsage;
        private bool _captureType;
        private bool _captureModel;
        private bool _captureStatus;
        private bool _sawEnvelope;
        private bool _sawUsage;

        private enum JsonState : byte
        {
            Start,
            Value,
            ValueOrArrayEnd,
            KeyOrObjectEnd,
            Key,
            Colon,
            CommaOrEnd,
            InKey,
            InString,
            InNumber,
            InLiteral,
            Done,
            Failed
        }

        public Dictionary<string, string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? RootType { get; private set; }
        public string? Model { get; private set; }
        public ModelLocation Location { get; private set; }
        public bool ModelInvalid { get; private set; }

        public bool IsDone => _state == JsonState.Done;

        public bool IsFailed => _state == JsonState.Failed;

        public static bool IsWhitespace(byte value) => value is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r';

        public void Reset()
        {
            _state = JsonState.Start;
            _depth = _pathLength = _usageDepth = _keyLength = _valueLength = _literalIndex = _unicodeDigits = 0;
            _keyOpaque = _valueInvalid = _escaped = _captureUsage = _captureType = false;
            RootType = null;
            Model = null;
            Location = ModelLocation.None;
            ModelInvalid = _captureModel = _captureStatus = _sawEnvelope = _sawUsage = false;
            Fields.Clear();
        }

        public void Consume(ReadOnlySpan<byte> bytes)
        {
            var index = 0;
            while (index < bytes.Length && _state != JsonState.Failed)
            {
                if (_state is JsonState.InKey or JsonState.InString)
                {
                    index = ConsumeString(bytes, index);
                }
                else if (Step(bytes[index]))
                {
                    index++;
                }
            }
        }

        private int ConsumeString(ReadOnlySpan<byte> bytes, int index)
        {
            while (index < bytes.Length)
            {
                if (_unicodeDigits > 0)
                {
                    if (!char.IsAsciiHexDigit((char)bytes[index]))
                    {
                        Fail();
                        return bytes.Length;
                    }
                    _unicodeDigits--;
                    index++;
                    continue;
                }

                if (_escaped)
                {
                    _escaped = false;
                    switch (bytes[index++])
                    {
                        case (byte)'u':
                            _unicodeDigits = 4;
                            break;
                        case (byte)'"' or (byte)'\\' or (byte)'/' or (byte)'b' or (byte)'f' or (byte)'n' or (byte)'r' or (byte)'t':
                            break;
                        default:
                            Fail();
                            return bytes.Length;
                    }
                    continue;
                }

                var remaining = bytes[index..];
                var stop = remaining.IndexOfAny((byte)'"', (byte)'\\');
                var text = stop < 0 ? remaining : remaining[..stop];
                if (text.IndexOfAnyInRange((byte)0, (byte)0x1F) >= 0)
                {
                    Fail();
                    return bytes.Length;
                }

                AppendText(text);
                index += text.Length;
                if (stop < 0)
                {
                    return index;
                }

                index++;
                if (remaining[stop] == (byte)'\\')
                {
                    _escaped = true;
                    if (_state == JsonState.InKey)
                    {
                        _keyOpaque = true;
                    }
                    else
                    {
                        if (observeModel && _captureType) ModelInvalid = true;
                        _valueInvalid = true;
                    }
                    continue;
                }

                EndString();
                return index;
            }

            return index;
        }

        private bool Step(byte value)
        {
            switch (_state)
            {
                case JsonState.Start:
                    if (IsWhitespace(value))
                    {
                        return true;
                    }
                    return value is (byte)'{' or (byte)'[' ? BeginValue(value) : Fail();

                case JsonState.Value:
                    return IsWhitespace(value) || BeginValue(value);

                case JsonState.ValueOrArrayEnd:
                    if (IsWhitespace(value))
                    {
                        return true;
                    }
                    return value == (byte)']' ? EndContainer() : BeginValue(value);

                case JsonState.KeyOrObjectEnd:
                    if (IsWhitespace(value))
                    {
                        return true;
                    }
                    if (value == (byte)'}')
                    {
                        return EndContainer();
                    }
                    return value == (byte)'"' ? BeginKey() : Fail();

                case JsonState.Key:
                    if (IsWhitespace(value))
                    {
                        return true;
                    }
                    return value == (byte)'"' ? BeginKey() : Fail();

                case JsonState.Colon:
                    if (IsWhitespace(value))
                    {
                        return true;
                    }
                    if (value != (byte)':')
                    {
                        return Fail();
                    }
                    _state = JsonState.Value;
                    return true;

                case JsonState.CommaOrEnd:
                {
                    if (IsWhitespace(value))
                    {
                        return true;
                    }
                    var inObject = _objects[_depth - 1];
                    if (value == (byte)',')
                    {
                        _state = inObject ? JsonState.Key : JsonState.Value;
                        return true;
                    }
                    return value == (inObject ? (byte)'}' : (byte)']') ? EndContainer() : Fail();
                }

                case JsonState.InNumber:
                    if (value is (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'+' or (byte)'.' or (byte)'e' or (byte)'E')
                    {
                        if (_captureUsage || observeModel)
                        {
                            AppendByte(value);
                        }
                        return true;
                    }
                    if (observeModel && !ModelInvalid) {
                        // The usage scanner tolerates malformed numbers; estimates require a well-formed envelope.
                        try {
                            var number = new Utf8JsonReader(_value.AsSpan(0, _valueLength));
                            ModelInvalid = _valueInvalid || !number.Read() || number.TokenType != JsonTokenType.Number || number.Read();
                        } catch (JsonException) {
                            ModelInvalid = true;
                        }
                    }
                    if (_captureUsage)
                    {
                        Record(ValueText());
                    }
                    EndValue();
                    // The terminating byte belongs to the enclosing container.
                    return false;

                case JsonState.InLiteral:
                    if (value != _literal[_literalIndex])
                    {
                        return Fail();
                    }
                    if (++_literalIndex < _literal.Length)
                    {
                        return true;
                    }
                    if (_captureUsage && !ReferenceEquals(_literal, NullLiteral))
                    {
                        Record(Encoding.ASCII.GetString(_literal));
                    }
                    EndValue();
                    return true;

                case JsonState.Done:
                    return IsWhitespace(value) || Fail();

                default:
                    return Fail();
            }
        }

        private void BeginModelValue(byte value) {
            var path = _path.AsSpan(0, _pathLength);
            var location = _depth == 1 ? ModelLocation.Root :
                path.SequenceEqual("response"u8) ? ModelLocation.Response :
                path.SequenceEqual("message"u8) ? ModelLocation.Message : ModelLocation.None;
            if (location == ModelLocation.None) return;
            var key = _key.AsSpan(0, _keyLength);
            if (_keyOpaque || key.SequenceEqual("error"u8) && value != (byte)'n') {
                ModelInvalid = true;
            } else if (serverSentEvents && _depth == 1 && (key.SequenceEqual("response"u8) || key.SequenceEqual("message"u8))) {
                if (_sawEnvelope) ModelInvalid = true;
                _sawEnvelope = true;
            } else if (key.SequenceEqual("usage"u8)) {
                if (_sawUsage) ModelInvalid = true;
                _sawUsage = true;
            } else if (_depth == 1 && key.SequenceEqual("type"u8)) {
                if (RootType != null || value != (byte)'"') ModelInvalid = true;
            } else if (key.SequenceEqual("status"u8)) {
                _captureStatus = value == (byte)'"';
            } else if (key.SequenceEqual("model"u8)) {
                if (Location != ModelLocation.None || value != (byte)'"') ModelInvalid = true;
                Location = location;
                _captureModel = !ModelInvalid;
            }
        }

        private bool BeginValue(byte value)
        {
            var named = _depth > 0 && _objects[_depth - 1];
            if (observeModel && named && (_depth == 1 || serverSentEvents && _depth == 2))
                BeginModelValue(value);
            if (value is (byte)'{' or (byte)'[')
            {
                return Push(value == (byte)'{', named);
            }

            if (_depth == 0)
            {
                return Fail();
            }

            _captureUsage = named && (_usageDepth > 0 || (!_keyOpaque && IsUsageName(_key.AsSpan(0, _keyLength))));
            _captureType = false;
            _valueLength = 0;
            _valueInvalid = false;

            switch (value)
            {
                case (byte)'"':
                    _captureType = named && _depth == 1 && !_keyOpaque && _key.AsSpan(0, _keyLength).SequenceEqual("type"u8);
                    _escaped = false;
                    _unicodeDigits = 0;
                    _state = JsonState.InString;
                    return true;

                case (byte)'-':
                case >= (byte)'0' and <= (byte)'9':
                    if (_captureUsage || observeModel)
                    {
                        AppendByte(value);
                    }
                    _state = JsonState.InNumber;
                    return true;

                case (byte)'t':
                    _literal = TrueLiteral;
                    break;

                case (byte)'f':
                    _literal = FalseLiteral;
                    break;

                case (byte)'n':
                    _literal = NullLiteral;
                    break;

                default:
                    return Fail();
            }

            _literalIndex = 1;
            _state = JsonState.InLiteral;
            return true;
        }

        private bool Push(bool isObject, bool named)
        {
            if (_depth == MaxDepth)
            {
                return Fail();
            }

            var before = _pathLength;
            var usage = false;
            if (named)
            {
                if (_pathLength > 0)
                {
                    _path[_pathLength++] = (byte)'.';
                }

                if (_keyOpaque)
                {
                    _path[_pathLength++] = (byte)'~';
                }
                else
                {
                    var key = _key.AsSpan(0, _keyLength);
                    key.CopyTo(_path.AsSpan(_pathLength));
                    _pathLength += key.Length;
                    usage = IsUsageName(key);
                }
            }

            _pathLengths[_depth] = before;
            _objects[_depth] = isObject;
            _usageContainers[_depth] = usage;
            if (usage)
            {
                _usageDepth++;
            }
            _depth++;
            _state = isObject ? JsonState.KeyOrObjectEnd : JsonState.ValueOrArrayEnd;
            return true;
        }

        private bool EndContainer()
        {
            _depth--;
            if (_usageContainers[_depth])
            {
                _usageDepth--;
            }
            _pathLength = _pathLengths[_depth];
            EndValue();
            return true;
        }

        private bool BeginKey()
        {
            _keyLength = 0;
            _keyOpaque = false;
            _escaped = false;
            _unicodeDigits = 0;
            _state = JsonState.InKey;
            return true;
        }

        private void AppendText(ReadOnlySpan<byte> text)
        {
            if (_state == JsonState.InKey)
            {
                if (_keyOpaque)
                {
                    return;
                }
                if (_keyLength + text.Length > MaxNameBytes)
                {
                    _keyOpaque = true;
                    return;
                }
                text.CopyTo(_key.AsSpan(_keyLength));
                _keyLength += text.Length;
            }
            else if ((_captureUsage || _captureType || _captureModel || _captureStatus) && !_valueInvalid)
            {
                if (_valueLength + text.Length > (_captureModel ? MaxNameBytes : MaxValueBytes))
                {
                    _valueInvalid = true;
                    return;
                }
                text.CopyTo(_value.AsSpan(_valueLength));
                _valueLength += text.Length;
            }
        }

        private void AppendByte(byte value)
        {
            if (_valueInvalid)
            {
                return;
            }
            if (_valueLength == MaxValueBytes)
            {
                _valueInvalid = true;
                return;
            }
            _value[_valueLength++] = value;
        }

        private void EndString()
        {
            if (_state == JsonState.InKey)
            {
                _state = JsonState.Colon;
                return;
            }

            if (_captureType)
            {
                // An unreadable type is still a typed event, never an untyped chunk.
                RootType = _valueInvalid ? "~" : Encoding.UTF8.GetString(_value, 0, _valueLength);
                if (observeModel && RootType is "error" or "response.failed" or "response.incomplete" or "response.cancelled")
                    ModelInvalid = true;
            }
            if (_captureStatus) {
                var status = _value.AsSpan(0, _valueLength);
                if (_valueInvalid || status.SequenceEqual("failed"u8) || status.SequenceEqual("incomplete"u8) ||
                    status.SequenceEqual("cancelled"u8) || status.SequenceEqual("error"u8)) ModelInvalid = true;
            }
            if (_captureModel) {
                if (_valueInvalid || _valueLength == 0) ModelInvalid = true;
                else Model = Encoding.UTF8.GetString(_value, 0, _valueLength);
            }
            if (_captureUsage)
            {
                Record(ValueText());
            }
            EndValue();
        }

        private void EndValue()
        {
            _captureUsage = false;
            _captureType = false;
            _captureModel = _captureStatus = false;
            if (_state != JsonState.Failed)
            {
                _state = _depth == 0 ? JsonState.Done : JsonState.CommaOrEnd;
            }
        }

        private string ValueText() => _valueInvalid ? "~" : Encoding.UTF8.GetString(_value, 0, _valueLength);

        private void Record(string value)
        {
            var key = _keyOpaque ? "~" : Encoding.UTF8.GetString(_key, 0, _keyLength);
            var path = _pathLength == 0 ? key : string.Concat(Encoding.UTF8.GetString(_path, 0, _pathLength), ".", key);
            if (!StoreMaximum(Fields, path, value))
            {
                Fail();
            }
        }

        private bool Fail()
        {
            _state = JsonState.Failed;
            return true;
        }

        private static bool IsUsageName(ReadOnlySpan<byte> name) =>
            Ascii.EqualsIgnoreCase(name, "usage"u8) ||
            Ascii.EqualsIgnoreCase(name, "usageMetadata"u8) ||
            Ascii.EqualsIgnoreCase(name, "billed_units"u8) ||
            Ascii.EqualsIgnoreCase(name, "amazon-bedrock-invocationMetrics"u8);
    }

    private sealed class ObservingStream(Stream destination, PassThroughUsageObserver observer) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => destination.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => destination.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => destination.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            destination.Write(buffer, offset, count);
            observer.Observe(buffer.AsSpan(offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            destination.Write(buffer);
            observer.Observe(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await destination.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            observer.Observe(buffer.Span);
        }
    }
}
