using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using TenantCopilot.Core.Options;

namespace TenantCopilot.Core.Rag;

public sealed record TextChunk(
    int ChunkIndex,
    string? SectionTitle,
    string Content,
    string ContentHash);

public interface IDocumentChunker
{
    IReadOnlyList<TextChunk> Chunk(string content, string? fallbackTitle = null);
}

/// <summary>
/// Markdown-aware chunker that tracks heading sections (#, ##, ###) and packs paragraphs
/// up to a target character budget with word-boundary-aligned trailing overlap.
/// </summary>
public sealed partial class MarkdownAwareTextChunker : IDocumentChunker
{
    private readonly int _chunkSizeChars;
    private readonly int _chunkOverlapChars;
    private readonly int _minChunkChars;

    public MarkdownAwareTextChunker(IOptions<RagOptions> options)
        : this(
            options.Value.Chunking.ChunkSizeChars,
            options.Value.Chunking.ChunkOverlapChars,
            options.Value.Chunking.MinChunkChars)
    {
    }

    public MarkdownAwareTextChunker(
        int chunkSizeChars = 800,
        int chunkOverlapChars = 120,
        int minChunkChars = 40)
    {
        _chunkSizeChars = Math.Max(50, chunkSizeChars);
        _chunkOverlapChars = Math.Clamp(chunkOverlapChars, 0, _chunkSizeChars / 2);
        _minChunkChars = Math.Clamp(minChunkChars, 1, _chunkSizeChars);
    }

    public IReadOnlyList<TextChunk> Chunk(string content, string? fallbackTitle = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        var sections = SplitIntoSections(normalized, fallbackTitle);

        var rawChunks = new List<(string? SectionTitle, string Text)>();
        foreach (var section in sections)
        {
            var packed = PackSectionParagraphs(section.Paragraphs);
            foreach (var text in packed)
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    rawChunks.Add((section.Title, text.Trim()));
                }
            }
        }

        if (rawChunks.Count == 0)
        {
            return [];
        }

        // Merge tiny trailing chunks into the previous chunk when safe and same section.
        var merged = new List<(string? SectionTitle, string Text)>();
        foreach (var item in rawChunks)
        {
            if (merged.Count > 0 &&
                item.Text.Length < _minChunkChars &&
                string.Equals(merged[^1].SectionTitle, item.SectionTitle, StringComparison.Ordinal) &&
                merged[^1].Text.Length + item.Text.Length + 2 <= _chunkSizeChars + _minChunkChars)
            {
                merged[^1] = (merged[^1].SectionTitle, $"{merged[^1].Text}\n\n{item.Text}");
            }
            else
            {
                merged.Add(item);
            }
        }

        return merged
            .Select((item, idx) => new TextChunk(
                ChunkIndex: idx,
                SectionTitle: item.SectionTitle,
                Content: item.Text,
                ContentHash: ComputeContentHash(item.Text)))
            .ToList();
    }

    public static Guid CreateDeterministicPointId(string tenantId, string documentId, int chunkIndex)
    {
        var raw = $"{tenantId}\0{documentId}\0{chunkIndex}";
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(raw), hash);
        return new Guid(hash[..16]);
    }

    public static string ComputeContentHash(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexStringLower(hash);
    }

    private static List<(string? Title, List<string> Paragraphs)> SplitIntoSections(string text, string? fallbackTitle)
    {
        var sections = new List<(string? Title, List<string> Paragraphs)>();
        string? currentTitle = string.IsNullOrWhiteSpace(fallbackTitle) ? null : fallbackTitle.Trim();
        var currentLines = new List<string>();

        void FlushSection()
        {
            var paragraphs = ExtractParagraphs(currentLines);
            if (paragraphs.Count > 0)
            {
                sections.Add((currentTitle, paragraphs));
            }
            currentLines.Clear();
        }

        foreach (var line in text.Split('\n'))
        {
            var headingMatch = HeadingRegex().Match(line);
            if (headingMatch.Success)
            {
                FlushSection();
                currentTitle = headingMatch.Groups[1].Value.Trim();
            }
            else
            {
                currentLines.Add(line);
            }
        }

        FlushSection();
        return sections;
    }

    private static List<string> ExtractParagraphs(List<string> lines)
    {
        var paragraphs = new List<string>();
        var sb = new StringBuilder();

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                if (sb.Length > 0)
                {
                    paragraphs.Add(sb.ToString().Trim());
                    sb.Clear();
                }
            }
            else
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }
                sb.Append(line.TrimEnd());
            }
        }

        if (sb.Length > 0)
        {
            paragraphs.Add(sb.ToString().Trim());
        }

        return paragraphs;
    }

    private List<string> PackSectionParagraphs(List<string> paragraphs)
    {
        var result = new List<string>();
        var buffer = string.Empty;

        foreach (var paragraph in paragraphs)
        {
            if (paragraph.Length > _chunkSizeChars)
            {
                if (!string.IsNullOrWhiteSpace(buffer))
                {
                    result.Add(buffer.Trim());
                    buffer = string.Empty;
                }

                result.AddRange(SliceLargeText(paragraph));
                continue;
            }

            if (buffer.Length == 0)
            {
                buffer = paragraph;
                continue;
            }

            if (buffer.Length + 2 + paragraph.Length <= _chunkSizeChars)
            {
                buffer = $"{buffer}\n\n{paragraph}";
                continue;
            }

            result.Add(buffer.Trim());

            var overlap = ExtractTrailingOverlap(buffer);
            buffer = overlap.Length > 0 && overlap.Length + 2 + paragraph.Length <= _chunkSizeChars
                ? $"{overlap}\n\n{paragraph}"
                : paragraph;
        }

        if (!string.IsNullOrWhiteSpace(buffer))
        {
            result.Add(buffer.Trim());
        }

        return result;
    }

    private List<string> SliceLargeText(string text)
    {
        var slices = new List<string>();
        var start = 0;

        while (start < text.Length)
        {
            var remaining = text.Length - start;
            if (remaining <= _chunkSizeChars)
            {
                var tail = text[start..].Trim();
                if (tail.Length > 0)
                {
                    slices.Add(tail);
                }
                break;
            }

            var end = start + _chunkSizeChars;
            var breakIndex = FindWordBreakBackward(text, end, start + (_chunkSizeChars / 2));
            var slice = text[start..breakIndex].Trim();
            if (slice.Length > 0)
            {
                slices.Add(slice);
            }

            if (_chunkOverlapChars == 0)
            {
                start = breakIndex;
            }
            else
            {
                var targetNext = Math.Max(start + 1, breakIndex - _chunkOverlapChars);
                var snappedNext = FindWordBreakForward(text, targetNext, breakIndex);
                start = snappedNext > start && snappedNext < breakIndex ? snappedNext : targetNext;
            }
        }

        return slices;
    }

    private string ExtractTrailingOverlap(string text)
    {
        if (_chunkOverlapChars <= 0 || text.Length == 0)
        {
            return string.Empty;
        }

        if (text.Length <= _chunkOverlapChars)
        {
            return text.Trim();
        }

        var start = text.Length - _chunkOverlapChars;
        var snapped = FindWordBreakForward(text, start, text.Length);
        return text[snapped..].Trim();
    }

    private static int FindWordBreakBackward(string text, int preferredEnd, int minEnd)
    {
        for (var i = preferredEnd; i >= minEnd; i--)
        {
            if (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return preferredEnd;
    }

    private static int FindWordBreakForward(string text, int preferredStart, int maxStart)
    {
        var idx = preferredStart;
        // If we landed mid-word, step forward to the next whitespace and skip it.
        if (idx > 0 && idx < text.Length && !char.IsWhiteSpace(text[idx - 1]) && !char.IsWhiteSpace(text[idx]))
        {
            while (idx < maxStart && !char.IsWhiteSpace(text[idx]))
            {
                idx++;
            }
        }

        while (idx < maxStart && char.IsWhiteSpace(text[idx]))
        {
            idx++;
        }

        return idx < maxStart ? idx : preferredStart;
    }

    [GeneratedRegex(@"^\s{0,3}#{1,3}\s+(.+?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();
}
