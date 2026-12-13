using System.IO.Compression;
using System.Net;
using System.Text;
using Shoggoth.Infrastructure.Llm;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Авто-определение лимитов endpoint'а (LlmProbe): /props (llama.cpp),
/// /models (OpenAI-совместимый список), проба зрения картинкой 1x1.
/// </summary>
public class LlmProbeTests
{
    [Fact]
    public async Task Probe_LlamaCppProps_ReadsContextSlotsAndModel()
    {
        // baseUrl заканчивается на /v1, но /props живёт в корне сервера —
        // проба должна дойти до корневого кандидата.
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/v1/props" => Json("{\"error\":\"not found\"}", HttpStatusCode.NotFound),
            "/props" => Json("""
                {
                  "model_path": "/models/qwen4-35b-a3b.gguf",
                  "total_slots": 2,
                  "default_generation_settings": { "n_ctx": 1048576, "n_parallel": 2 }
                }
                """),
            "/v1/chat/completions" => Json(
                "{\"error\":\"This model does not support image inputs\"}",
                HttpStatusCode.BadRequest),
            _ => Json("{}", HttpStatusCode.NotFound),
        });

        var result = await LlmProbe.ProbeAsync("http://x/v1", handler: handler);

        Assert.Equal(1048576, result.ContextTokens);
        Assert.Equal(2, result.ParallelSlots);
        Assert.Equal("qwen4-35b-a3b", result.ModelName);
        Assert.False(result.Vision);
    }

    [Fact]
    public async Task Probe_PropsWithoutModels_FallsBackToModelsList()
    {
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/v1/props" => Json("{}", HttpStatusCode.NotFound),
            "/props" => Json("{}", HttpStatusCode.NotFound),
            "/v1/models" => Json("""{"data":[{"id":"qwen4-nvfp4","object":"model"}]}"""),
            "/v1/chat/completions" => Json("{}", HttpStatusCode.InternalServerError),
            _ => Json("{}", HttpStatusCode.NotFound),
        });

        var result = await LlmProbe.ProbeAsync("http://x/v1", handler: handler);

        Assert.Null(result.ContextTokens);
        Assert.Null(result.ParallelSlots);
        Assert.Equal("qwen4-nvfp4", result.ModelName);
        // 500 без ключевых слов — зрение не определено, а не «нет».
        Assert.Null(result.Vision);
    }

    [Fact]
    public async Task Probe_VisionProbe_AcceptedImage_True()
    {
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/v1/chat/completions" => Json("""{"choices":[{"message":{"content":"pong"}}]}"""),
            _ => Json("{}", HttpStatusCode.NotFound),
        });

        var result = await LlmProbe.ProbeAsync("http://x/v1", handler: handler);

        Assert.True(result.Vision);
        // Проба действительно ушла с картинкой и одним токеном.
        var body = handler.Bodies.Single();
        Assert.Contains("image_url", body);
        Assert.Contains("data:image/png;base64,", body);
        Assert.Contains("\"max_tokens\":1", body);
    }

    [Fact]
    public async Task Probe_VisionProbe_MultimodalError_False()
    {
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/v1/chat/completions" => Json(
                "{\"error\":\"multimodal input is not supported by this model\"}",
                HttpStatusCode.BadRequest),
            _ => Json("{}", HttpStatusCode.NotFound),
        });

        var result = await LlmProbe.ProbeAsync("http://x/v1", handler: handler);

        Assert.False(result.Vision);
    }

    [Fact]
    public async Task Probe_VisionProbe_OtherError_Unknown()
    {
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/v1/chat/completions" => Json(
                "{\"error\":\"internal server error\"}", HttpStatusCode.InternalServerError),
            _ => Json("{}", HttpStatusCode.NotFound),
        });

        var result = await LlmProbe.ProbeAsync("http://x/v1", handler: handler);

        Assert.Null(result.Vision);
    }

    [Fact]
    public async Task Probe_UnreachableServer_NoFindingsNoThrow()
    {
        var handler = new RoutingHandler(_ => throw new HttpRequestException("down"));

        var result = await LlmProbe.ProbeAsync("http://x/v1", handler: handler);

        Assert.Null(result.ContextTokens);
        Assert.Null(result.ParallelSlots);
        Assert.Null(result.ModelName);
        Assert.Null(result.Vision);
        Assert.NotEmpty(result.Notes);
    }

    [Fact]
    public void TinyPng_IsValidPngStructure()
    {
        var png = TinyPng.Create();

        // Сигнатура PNG.
        Assert.Equal(
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },
            png.Take(8).ToArray());

        // Первый чанк — IHDR 1x1, 8 бит/канал, цвет 2 (RGB).
        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(1, ReadBigEndianInt(png, 16));
        Assert.Equal(1, ReadBigEndianInt(png, 20));
        Assert.Equal(8, png[24]);
        Assert.Equal(2, png[25]);

        // CRC каждого чанка сходится с независимой побитовой реализацией.
        AssertCrc(png, 8, 13); // IHDR: [len][type][data][crc], data = 13 байт
        var idatOffset = FindChunk(png, "IDAT");
        Assert.True(idatOffset > 0);
        AssertCrc(png, idatOffset, ReadBigEndianInt(png, idatOffset));

        // IDAT распаковывается в один сканлайн: фильтр=0 + красный пиксель.
        var idat = ExtractChunk(png, idatOffset);
        using var decompressed = new MemoryStream();
        using (var zlib = new ZLibStream(new MemoryStream(idat), CompressionMode.Decompress, leaveOpen: true))
        {
            zlib.CopyTo(decompressed);
        }

        Assert.Equal(new byte[] { 0x00, 0xFF, 0x00, 0x00 }, decompressed.ToArray());
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private static HttpResponseMessage Json(
        string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static int ReadBigEndianInt(byte[] data, int offset) =>
        (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

    private static int FindChunk(byte[] png, string type)
    {
        for (var i = 8; i + 8 <= png.Length; i++)
        {
            if (Encoding.ASCII.GetString(png, i + 4, 4) == type)
            {
                return i;
            }
        }

        return -1;
    }

    private static byte[] ExtractChunk(byte[] png, int chunkOffset)
    {
        var length = ReadBigEndianInt(png, chunkOffset);
        return png[(chunkOffset + 8)..(chunkOffset + 8 + length)];
    }

    /// <summary>CRC32 побитово (независимо от табличного в TinyPng).</summary>
    private static void AssertCrc(byte[] png, int chunkOffset, int length)
    {
        // CRC лежит сразу за данными чанка: [len][type][data][crc].
        var stored = ReadBigEndianInt(png, chunkOffset + 8 + length);
        uint crc = 0xFFFFFFFF;
        for (var i = chunkOffset + 4; i < chunkOffset + 8 + length; i++)
        {
            crc ^= png[i];
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        Assert.Equal(crc ^ 0xFFFFFFFFu, (uint)stored);
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _route;

        public List<string> Bodies { get; } = [];

        public RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> route) => _route = route;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return _route(request);
        }
    }
}