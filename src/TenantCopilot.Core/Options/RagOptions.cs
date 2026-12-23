namespace TenantCopilot.Core.Options;

public sealed class RagOptions
{
    public const string SectionName = "Rag";

    public EmbeddingConfig Embeddings { get; set; } = new();

    public VectorStoreConfig VectorStore { get; set; } = new();

    public ChunkingConfig Chunking { get; set; } = new();

    public HybridSearchConfig Search { get; set; } = new();

    public IngestionConfig Ingestion { get; set; } = new();
}

public sealed class EmbeddingConfig
{
    /// <summary>
    /// Supported values: "Mock", "Gemini", "OpenAI", "Ollama".
    /// </summary>
    public string Provider { get; set; } = "Mock";

    public string Model { get; set; } = "hash-embed-256";

    public string? ApiKey { get; set; }

    public string? Endpoint { get; set; }

    public int Dimensions { get; set; } = 256;

    /// <summary>
    /// Pricing metadata used by UsageMeteringEmbeddingGenerator to estimate per-tenant USD cost.
    /// </summary>
    public decimal CostPer1MTokens { get; set; } = 0m;
}

public sealed class VectorStoreConfig
{
    /// <summary>
    /// Supported values: "InMemory", "Qdrant".
    /// </summary>
    public string Provider { get; set; } = "InMemory";

    public string Endpoint { get; set; } = "http://localhost:6333";

    public string? ApiKey { get; set; }

    public string CollectionName { get; set; } = "tenant_copilot_chunks";
}

public sealed class ChunkingConfig
{
    public int ChunkSizeChars { get; set; } = 800;

    public int ChunkOverlapChars { get; set; } = 120;

    public int MinChunkChars { get; set; } = 40;
}

public sealed class HybridSearchConfig
{
    public int DefaultTopK { get; set; } = 5;

    public int MaxTopK { get; set; } = 20;

    public double DenseWeight { get; set; } = 0.65;

    public double LexicalWeight { get; set; } = 0.35;

    public int RrfK { get; set; } = 60;

    public double MinDenseScoreWhenNoLexicalMatch { get; set; } = 0.15;

    public int MaxContextChars { get; set; } = 6000;
}

public sealed class IngestionConfig
{
    public long MaxUploadBytes { get; set; } = 2_097_152;

    public int MaxBatchSize { get; set; } = 50;

    public bool SkipUnchangedDocuments { get; set; } = true;
}
