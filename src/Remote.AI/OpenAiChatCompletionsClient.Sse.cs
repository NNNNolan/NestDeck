using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Remote.Core.AI;

namespace Remote.AI;

public sealed partial class OpenAiChatCompletionsClient
{
    private async Task<AiSshChatTurn> CompleteSseAsync(
        AiRequest request,
        Stream stream,
        string? key,
        byte[]? keyBytes,
        Action<string> publishPreview,
        CancellationToken token)
    {
        var parser = new SseResponseParser(request.Protocol, key);
        var rawResponse = new ArrayBufferWriter<byte>(ResponseReadBufferBytes);
        var previousBoundary = 0;
        var previewScannedLength = 0;
        var parsedBytes = 0;
        try
        {
            await ReadResponseChunksAsync(
                    stream, ReadChunk, MaximumResponseBytes, token)
                .ConfigureAwait(false);
            ReadLines(atEnd: true);
            var content = parser.GetContent();
            return new AiSshChatTurn(FinalizeResponseContent(request.ConversationId, content, key), []);
        }
        finally
        {
            rawResponse.Clear();
        }

        void ReadChunk(ReadOnlyMemory<byte> chunk)
        {
            token.ThrowIfCancellationRequested();
            rawResponse.Write(chunk.Span);
            if (keyBytes is not null)
            {
                var keySearchStart = Math.Max(
                    0,
                    rawResponse.WrittenCount - keyBytes.Length + 1);
                if (rawResponse.WrittenSpan[keySearchStart..].IndexOf(keyBytes) >= 0)
                {
                    throw Error(AiErrorCategory.BlockedByLocalPolicy);
                }
            }

            ReadLines(atEnd: false);
        }

        void ReadLines(bool atEnd)
        {
            var span = rawResponse.WrittenSpan;
            var offset = parsedBytes;
            while (offset < span.Length)
            {
                var terminator = span[offset..].IndexOfAny((byte)'\r', (byte)'\n');
                if (!atEnd && (terminator < 0 ||
                    offset + terminator == span.Length - 1 && span[^1] == '\r'))
                {
                    break;
                }

                var firstLine = offset == 0;
                var line = ReadSseLine(span, ref offset, out var terminatorLength);
                if (firstLine && line.StartsWith("\uFEFF"u8))
                {
                    line = line[3..];
                }

                _ = StrictUtf8.GetCharCount(line);
                parser.ReadLine(line, terminatorLength);
            }

            if (span.Length - offset > MaximumLineBytes + 1)
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            parsedBytes = offset;

            // Limit repeated prefix validation. The full response is still checked and returned.
            if (!atEnd && parser.ContentLength > previewScannedLength &&
                parser.ContentLength <= MaximumLineBytes)
            {
                previewScannedLength = parser.ContentLength;
                var snapshot = parser.GetTextSoFar();
                var boundary = LastCompletedParagraph(snapshot);
                if (boundary > previousBoundary)
                {
                    previousBoundary = boundary;
                    var prefix = snapshot[..boundary];
                    // Multiline credential and control-sequence candidates need the full response.
                    if (!OpenPreviewSpan().IsMatch(prefix))
                    {
                        publishPreview(FinalizeResponseContent(request.ConversationId, prefix, key));
                    }
                }
            }
        }
    }

    private static int LastCompletedParagraph(string text)
    {
        // A trailing incomplete line can finish a credential, URL or Markdown construct.
        var unix = text.LastIndexOf("\n\n", StringComparison.Ordinal);
        var windows = text.LastIndexOf("\r\n\r\n", StringComparison.Ordinal);
        return Math.Max(unix < 0 ? 0 : unix + 2, windows < 0 ? 0 : windows + 4);
    }

    // These tokens can start spans that remain undecidable across blank lines.
    [GeneratedRegex(@"(?i)\0|\x1B|-----BEGIN|\b(?:authorization|cookie|passwd|pass(?:word|phrase)?|pwd|secret|client[_-]?secret|api[_-]?key|access[_-]?token|refresh[_-]?token|token|private[_-]?key)\b", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex OpenPreviewSpan();

    private sealed class SseResponseParser(AiProtocol protocol, string? key)
    {
        private readonly StringBuilder _content = new();
        private readonly ArrayBufferWriter<byte> _eventData = new(1024);
        private readonly AnthropicSseState? _anthropicState =
            protocol == AiProtocol.AnthropicMessages ? new AnthropicSseState() : null;
        private string _eventType = "message";
        private int _eventBytes;
        private bool _hasData;
        private bool _hasEventField;
        private bool _sawFinish;
        private bool _completed;

        public int ContentLength => _content.Length;

        public string GetTextSoFar() => _content.ToString();

        public string GetContent() => _completed && _content.Length != 0
            ? _content.ToString()
            : throw Error(AiErrorCategory.InvalidResponse);

        public void ReadLine(ReadOnlySpan<byte> line, int terminatorLength)
        {
            if (_completed || line.Length > MaximumLineBytes)
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            if (line.IsEmpty)
            {
                if (_hasData && !TryReadSseEvent(
                        protocol, _eventType, _eventData.WrittenMemory, key, _content,
                        ref _sawFinish, ref _completed, _anthropicState))
                {
                    throw Error(AiErrorCategory.InvalidResponse);
                }

                _eventData.Clear();
                _eventType = "message";
                _eventBytes = 0;
                _hasData = false;
                _hasEventField = false;
                return;
            }

            var lineBytes = line.Length + terminatorLength;
            if (lineBytes > MaximumEventBytes - _eventBytes)
            {
                throw Error(AiErrorCategory.InvalidResponse);
            }

            _eventBytes += lineBytes;
            if (line[0] == (byte)':')
            {
                return;
            }

            var colonIndex = line.IndexOf((byte)':');
            var name = colonIndex < 0 ? line : line[..colonIndex];
            var value = ReadSseFieldValue(line, colonIndex);
            if (name.SequenceEqual("event"u8))
            {
                if (_hasEventField)
                {
                    throw Error(AiErrorCategory.InvalidResponse);
                }

                _hasEventField = true;
                _eventType = value.IsEmpty ? "message" : StrictUtf8.GetString(value);
            }
            else if (name.SequenceEqual("data"u8))
            {
                if (_hasData)
                {
                    _eventData.Write("\n"u8);
                }

                _eventData.Write(value);
                _hasData = true;
            }
        }
    }
}
