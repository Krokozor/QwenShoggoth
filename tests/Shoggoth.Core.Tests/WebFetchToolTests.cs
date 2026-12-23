using System.Net;
using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Web;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// webfetch (TOOL_EXPANSION волна W, порт QP): пайплайн Fetch → Readability →
/// Convert → Target на mock-хендлере (без сети): редиректы same-origin, бюджет
/// ответа, режимы full/outline/section/element, валидация URL, trust-notice.
/// </summary>
public class WebFetchToolTests
{
    private const string BaseUrl = "http://example.com/page";

    private static readonly ToolLimitsOptions Limits = new();

    private static WebFetchTool NewTool(Func<HttpRequestMessage, HttpResponseMessage> responder,
        out MockHandler handler)
    {
        handler = new MockHandler(responder);
        return new WebFetchTool(Limits, new HttpClient(handler));
    }

    private static string Html(int textLength = 300) =>
        "<html><body><nav>menu</nav><main><h1>Заголовок</h1><p>"
        + new string('т', textLength) + "</p><table><tr><th>A</th><th>B</th></tr>"
        + "<tr><td>1</td><td>2</td></tr></table><pre>code()</pre></main></body></html>";

    private static HttpResponseMessage HtmlResponse(string html = "", HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    [Fact]
    public async Task Html_FullMode_MarkdownWithTrustNotice()
    {
        var tool = NewTool(_ => HtmlResponse(Html()), out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}"}""", TestContext());

        Assert.Contains("Загружено http://example.com/page (HTTP 200)", result);
        Assert.Contains("недостоверным данным", result); // trust-notice
        Assert.Contains("# Заголовок", result);          // markdown-заголовок
        Assert.DoesNotContain("<nav>", result);          // chrome срезан
    }

    [Fact]
    public async Task OutlineMode_StructuralSummary()
    {
        var tool = NewTool(_ => HtmlResponse(Html()), out _);

        var result = await tool.ExecuteAsync(
            $$"""{"url":"{{BaseUrl}}","mode":"outline"}""", TestContext());

        Assert.Contains("## Заголовки", result);
        Assert.Contains("Таблиц: 1", result);
        Assert.Contains("table:0", result); // доступные селекторы
    }

    [Fact]
    public async Task OutlineMode_WithFormatHtml_StillStructuralSummary()
    {
        // format=html в outline не переопределяет режим (в описании параметра
        // format — «ignored in outline mode»): раньше outline+format=html
        // возвращал сырой HTML всей страницы вместо дешёвого резюме.
        var tool = NewTool(_ => HtmlResponse(Html()), out _);

        var result = await tool.ExecuteAsync(
            $$"""{"url":"{{BaseUrl}}","mode":"outline","format":"html"}""", TestContext());

        Assert.Contains("## Заголовки", result);
        Assert.DoesNotContain("<main>", result);
        Assert.DoesNotContain("<nav>", result);
    }

    [Fact]
    public async Task FormatHtml_WithoutOutline_ReturnsRawHtml()
    {
        // Контрольная пара к outline+html: format=html без режима outline
        // по-прежнему отдаёт страницу как есть (без парсинга).
        var tool = NewTool(_ => HtmlResponse(Html()), out _);

        var result = await tool.ExecuteAsync(
            $$"""{"url":"{{BaseUrl}}","format":"html"}""", TestContext());

        Assert.Contains("<main>", result);
        Assert.Contains("<nav>menu</nav>", result);
    }

    [Fact]
    public async Task SectionMode_ExtractsUnderHeading()
    {
        var html = "<html><body><main><h1>Часть A</h1><p>" + new string('a', 250)
            + "</p><h2>Часть B</h2><p>" + new string('b', 250) + "</p></main></body></html>";
        var tool = NewTool(_ => HtmlResponse(html), out _);

        var result = await tool.ExecuteAsync(
            $$"""{"url":"{{BaseUrl}}","section":"Часть B"}""", TestContext());

        Assert.Contains("## Часть B", result);
        Assert.DoesNotContain("Часть A", result);
    }

    [Fact]
    public async Task ElementMode_TableExtraction()
    {
        var tool = NewTool(_ => HtmlResponse(Html()), out _);

        var result = await tool.ExecuteAsync(
            $$"""{"url":"{{BaseUrl}}","element":"table:0"}""", TestContext());

        Assert.Contains("| A | B |", result);
        Assert.Contains("| 1 | 2 |", result);
    }

    [Fact]
    public async Task ElementMode_OutOfRange_Error()
    {
        var tool = NewTool(_ => HtmlResponse(Html()), out _);

        var result = await tool.ExecuteAsync(
            $$"""{"url":"{{BaseUrl}}","element":"table:5"}""", TestContext());

        Assert.Contains("не найден", result);
    }

    [Fact]
    public async Task Redirect_SameOrigin_Followed()
    {
        var calls = 0;
        var tool = NewTool(_ =>
        {
            calls++;
            return calls == 1
                ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://example.com/other") } }
                : HtmlResponse(Html());
        }, out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}"}""", TestContext());

        Assert.Equal(2, calls);
        Assert.Contains("http://example.com/other", result);
    }

    [Fact]
    public async Task Redirect_CrossOrigin_NotFollowed()
    {
        var tool = NewTool(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("http://evil.com/other") },
        }, out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}"}""", TestContext());

        Assert.Contains("cross-origin", result);
    }

    [Fact]
    public async Task Redirect_WithCredentials_NotFollowed()
    {
        // Аудит 2026-12-23 (раунд 2) #4: исходный URL отклоняет credentials
        // в UserInfo — редирект на тот же хост с user:pass@ не должен обходить
        // эту политику (второй запрос не делается).
        var calls = 0;
        var tool = NewTool(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("http://user:pass@example.com/other") },
            };
        }, out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}"}""", TestContext());

        Assert.Equal(1, calls);
        Assert.Contains("credentials", result);
    }

    [Fact]
    public async Task Redirect_MaxExceeded_Error()
    {
        var tool = NewTool(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("http://example.com/loop") },
        }, out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}"}""", TestContext());

        Assert.Contains("превышен максимум редиректов", result);
    }

    [Fact]
    public async Task DeclaredTooLarge_RejectedWithoutDownload()
    {
        // Тело больше бюджета (max_bytes=100), заявленный Content-Length виден.
        var tool = NewTool(_ => HtmlResponse(Html()), out _);

        var result = await tool.ExecuteAsync(
            $$"""{"url":"{{BaseUrl}}","max_bytes":100}""", TestContext());

        Assert.Contains("слишком большой", result);
        Assert.Contains("max_bytes=0", result); // подсказка
    }

    [Fact]
    public async Task StreamedTooLarge_Rejected()
    {
        // Неизвестная длина (chunked) + тело больше бюджета.
        var tool = NewTool(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent(Encoding.UTF8.GetBytes(Html()), "text/html"),
        }, out _);

        var result = await tool.ExecuteAsync(
            $$"""{"url":"{{BaseUrl}}","max_bytes":100}""", TestContext());

        Assert.Contains("превысил лимит", result);
    }

    [Fact]
    public async Task MaxBytesZero_NoLimit()
    {
        var tool = NewTool(_ => HtmlResponse(Html()), out _);

        var result = await tool.ExecuteAsync(
            $$"""{"url":"{{BaseUrl}}","max_bytes":0}""", TestContext());

        Assert.Contains("HTTP 200", result);
    }

    [Fact]
    public async Task DefaultMaxBytesMinusOne_BypassesBudget()
    {
        // -1 в настройках = бюджета нет: ответ крупнее дефолтных 5 МБ проходит.
        var body = new string('x', 5 * 1024 * 1024 + 1024);
        var limits = new ToolLimitsOptions();
        limits.WebFetch.DefaultMaxBytes = -1;
        var tool = new WebFetchTool(
            limits, new HttpClient(new MockHandler(_ => TextResponse(body))));

        var result = await tool.ExecuteAsync(
            """{"url":"http://example.test/big.txt"}""", TestContext());

        Assert.Contains("HTTP 200", result);
        Assert.DoesNotContain("слишком большой", result);
        Assert.DoesNotContain("превысил лимит", result);
    }

    [Fact]
    public async Task TimeoutMinusOne_RequestSucceeds()
    {
        // -1 = без таймаута: запрос выполняется штатно (CancelAfter не ставится).
        var limits = new ToolLimitsOptions();
        limits.WebFetch.TimeoutSeconds = -1;
        var tool = new WebFetchTool(
            limits, new HttpClient(new MockHandler(_ => HtmlResponse(Html()))));

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}"}""", TestContext());

        Assert.Contains("HTTP 200", result);
    }

    [Theory]
    [InlineData("ftp://example.com/file")]
    [InlineData("file:///c:/windows/win.ini")]
    public async Task UnsupportedScheme_Error(string url)
    {
        var tool = NewTool(_ => HtmlResponse(), out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{url}}"}""", TestContext());

        Assert.Contains("неподдерживаемая схема", result);
    }

    [Fact]
    public async Task CredentialsInUrl_Error()
    {
        var tool = NewTool(_ => HtmlResponse(), out _);

        var result = await tool.ExecuteAsync(
            """{"url":"http://user:pass@example.com/"}""", TestContext());

        Assert.Contains("credentials", result);
    }

    [Fact]
    public async Task UrlTooLong_Error()
    {
        var tool = NewTool(_ => HtmlResponse(), out _);
        var longUrl = BaseUrl + new string('/', 3000);

        var result = await tool.ExecuteAsync($$"""{"url":"{{longUrl}}"}""", TestContext());

        Assert.Contains("превышает максимальную длину", result);
    }

    [Fact]
    public async Task UnsupportedContentType_Error()
    {
        var tool = NewTool(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") },
            },
        }, out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}"}""", TestContext());

        Assert.Contains("неподдерживаемый тип контента", result);
    }

    [Fact]
    public async Task Charset_Windows1251_DecodedCorrectly()
    {
        // Аудит: windows-1251/shift_jis/EUC-KR/GBK отсутствуют в BCL .NET (Core)
        // без CodePages-провайдера — GetEncoding бросал ArgumentException, и
        // фолбэк UTF-8 молча ронял кириллицу в U+FFFD/мохибэк. Статический
        // конструктор тулзы регистрирует провайдер; GetEncoding — в резондере
        // (тулза уже сконструирована к моменту запроса).
        var html = "<html><body><main><h1>Привет</h1><p>" + new string('т', 250)
            + "</p></main></body></html>";
        var tool = NewTool(_ =>
        {
            var cp1251 = Encoding.GetEncoding("windows-1251");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(cp1251.GetBytes(html))
                {
                    Headers =
                    {
                        // Parse, а не конструктор: значение с параметрами
                        // (charset) конструктор MediaTypeHeaderValue не принимает.
                        ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                            "text/html; charset=windows-1251"),
                    },
                },
            };
        }, out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}"}""", TestContext());

        Assert.Contains("Привет", result);
        Assert.DoesNotContain('\uFFFD', result); // ни одного replacement-символа
    }

    [Fact]
    public async Task TextFormat_RawContent()
    {
        var tool = NewTool(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("plain text body", Encoding.UTF8, "text/plain"),
        }, out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}","format":"text"}""", TestContext());

        Assert.Contains("plain text body", result);
    }

    [Fact]
    public async Task JsonFormat_PassesThrough()
    {
        var tool = NewTool(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
        }, out _);

        var result = await tool.ExecuteAsync($$"""{"url":"{{BaseUrl}}"}""", TestContext());

        Assert.Contains("""{"ok":true}""", result);
    }

    [Fact]
    public async Task MissingUrl_BinderError()
    {
        var tool = NewTool(_ => HtmlResponse(), out _);

        // Строгий биндинг (волна R): required отсутствует → исключение наружу
        // (реестр превратит в «Error: …»).
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => tool.ExecuteAsync("""{"format":"text"}""", TestContext()));
    }

    [Fact]
    public void Definition_SchemaIsValid()
    {
        var tool = NewTool(_ => HtmlResponse(), out _);

        using var document = System.Text.Json.JsonDocument.Parse(tool.Definition.ParametersJsonSchema);
        Assert.Equal("object", document.RootElement.GetProperty("type").GetString());
        Assert.Equal("webfetch", tool.Definition.Name);
        Assert.True(document.RootElement.GetProperty("properties").TryGetProperty("url", out _));
        var required = document.RootElement.GetProperty("required");
        Assert.Equal("url", required[0].GetString());
    }

    [Fact]
    public async Task RelativeRedirects_ResolvedAgainstCurrentUrl()
    {
        // Относительный Location принадлежит URL, породившему ответ, а не
        // исходному (порт QP RelativeRedirects_AreResolvedAgainstCurrentUrl).
        var requests = new List<string>();
        var responses = new[]
        {
            Redirect("/dir/next"),
            Redirect("page"),
            TextResponse("redirected"),
        };
        var index = 0;
        var tool = NewTool(request =>
        {
            requests.Add(request.RequestUri!.ToString());
            return responses[index++];
        }, out _);

        var result = await tool.ExecuteAsync(
            """{"url":"http://example.test/start"}""", TestContext());

        Assert.Contains("Загружено http://example.test/dir/page", result);
        Assert.Contains("redirected", result);
        Assert.Equal(
            ["http://example.test/start", "http://example.test/dir/next", "http://example.test/dir/page"],
            requests);
    }

    [Fact]
    public async Task LargeOutput_NotTruncatedByTool()
    {
        // Тулза не режет свой вывод — каппинг в контекст это отдельный слой
        // AgentLoop (порт QP LargeOutput_IsNotTruncatedBeforeGlobalAutoCap).
        var marker = "END-OF-DOCUMENT";
        var body = new string('x', 200_100) + marker;
        var tool = NewTool(_ => TextResponse(body), out _);

        var result = await tool.ExecuteAsync(
            """{"url":"http://example.test/large.txt"}""", TestContext());

        Assert.True(result.EndsWith(marker, StringComparison.Ordinal),
            "тулза не должна обрезать вывод до автокаппинга AgentLoop");
        Assert.True(result.Length > 200_000);
    }

    private static HttpResponseMessage TextResponse(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/plain") };

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };

    private static ToolContext TestContext() => new() { AgentId = AgentId.New() };

    private sealed class MockHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public MockHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    /// <summary>Контент без известной длины (chunked): declared-проверка пропускается.</summary>
    private sealed class UnknownLengthContent : HttpContent
    {
        private readonly byte[] _data;
        private readonly string _contentType;

        public UnknownLengthContent(byte[] data, string contentType)
        {
            _data = data;
            _contentType = contentType;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(_data, 0, _data.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}