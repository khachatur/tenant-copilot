using Microsoft.Extensions.AI;

namespace TenantCopilot.Core.Rag;

/// <summary>
/// Zero-dependency deterministic feature-hashing embedding generator (FNV-1a signed hashing
/// over tokens, word bigrams, and character trigrams, L2-normalized) so the full Hybrid RAG
/// pipeline works out-of-the-box without external API keys.
/// </summary>
public sealed class DeterministicHashEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly int _dimensions;
    private readonly string _modelId;

    public DeterministicHashEmbeddingGenerator(int dimensions = 256, string modelId = "hash-embed-256")
    {
        _dimensions = Math.Clamp(dimensions, 16, 4096);
        _modelId = string.IsNullOrWhiteSpace(modelId) ? $"hash-embed-{_dimensions}" : modelId;
        Metadata = new EmbeddingGeneratorMetadata("Mock", defaultModelId: _modelId, defaultModelDimensions: _dimensions);
    }

    public EmbeddingGeneratorMetadata Metadata { get; }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var inputList = values as IList<string> ?? values.ToList();
        var dims = options?.Dimensions is > 0 ? Math.Clamp(options.Dimensions.Value, 16, 4096) : _dimensions;
        var embeddings = new GeneratedEmbeddings<Embedding<float>>(inputList.Count);
        long totalTokens = 0;

        foreach (var text in inputList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var vector = EmbedText(text ?? string.Empty, dims);
            embeddings.Add(new Embedding<float>(vector) { ModelId = _modelId });
            totalTokens += EstimateTokens(text ?? string.Empty);
        }

        embeddings.Usage = new UsageDetails
        {
            InputTokenCount = totalTokens,
            OutputTokenCount = 0,
            TotalTokenCount = totalTokens
        };

        return Task.FromResult(embeddings);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType == typeof(EmbeddingGeneratorMetadata))
        {
            return Metadata;
        }

        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
    }

    private static float[] EmbedText(string text, int dimensions)
    {
        var vector = new float[dimensions];
        var tokens = Bm25Scorer.Tokenize(text);

        if (tokens.Count == 0)
        {
            return vector;
        }

        // Unigrams carry primary semantic/keyword weight.
        foreach (var token in tokens)
        {
            AddFeature(vector, $"w:{token}", 2.0f);

            // Character trigrams provide light fuzzy/morphological similarity.
            if (token.Length >= 3)
            {
                for (var i = 0; i <= token.Length - 3; i++)
                {
                    AddFeature(vector, $"c:{token.AsSpan(i, 3)}", 0.35f);
                }
            }
        }

        // Word bigrams capture short phrases.
        for (var i = 0; i < tokens.Count - 1; i++)
        {
            AddFeature(vector, $"b:{tokens[i]}_{tokens[i + 1]}", 1.0f);
        }

        // L2 normalize for cosine similarity.
        var sumSquares = 0.0;
        for (var i = 0; i < vector.Length; i++)
        {
            sumSquares += (double)vector[i] * vector[i];
        }

        var norm = Math.Sqrt(sumSquares);
        if (norm > 1e-12)
        {
            var invNorm = (float)(1.0 / norm);
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] *= invNorm;
            }
        }

        return vector;
    }

    private static void AddFeature(float[] vector, string feature, float weight)
    {
        var hash = Fnv1a32(feature);
        var index = (int)(hash % (uint)vector.Length);
        var sign = ((hash >> 31) & 1) == 0 ? 1.0f : -1.0f;
        vector[index] += sign * weight;
    }

    private static uint Fnv1a32(string text)
    {
        const uint offsetBasis = 2166136261;
        const uint prime = 16777619;

        var hash = offsetBasis;
        foreach (var ch in text)
        {
            hash ^= ch;
            hash *= prime;
        }

        return hash;
    }

    private static long EstimateTokens(string text) =>
        text.Length == 0 ? 0 : Math.Max(1, (long)Math.Ceiling(text.Length / 4.0));
}
