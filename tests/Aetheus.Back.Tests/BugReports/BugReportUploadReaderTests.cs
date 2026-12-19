// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using Aetheus.Back.Components.BugReports;
using Microsoft.AspNetCore.Http;

namespace Aetheus.Back.Tests.BugReports;

/// <summary>The multipart reader of the bug report endpoint, on a real multipart body (no mock of the framing).</summary>
public sealed class BugReportUploadReaderTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private const string Json = """
        {"reportId":"11111111-2222-3333-4444-555555555555","createdAt":"2026-12-18T10:00:00Z","appName":"app","appVersion":"1.0",
         "environment":"test","user":{"id":"1","name":"N","roles":["a"]},"page":{"url":"https://x.test/","title":"T"},
         "description":"it breaks","jsState":{"a":1},"dotnetState":{"b":2}}
        """;

    [Fact]
    public async Task ValidReportWithScreenshot_IsAccepted()
    {
        var result = await ReadAsync(Body(("report", "application/json", Encoding.UTF8.GetBytes(Json)), ("screenshot", "image/png", Png)));

        Assert.Null(result.Refusal);
        Assert.NotNull(result.Upload);
        Assert.Equal("it breaks", result.Upload.Report.Description);
        Assert.Equal(Png, result.Upload.Screenshot);
        Assert.Equal("""{"a":1}""", result.Upload.JsStateJson);
    }

    [Fact]
    public async Task ScreenshotBeforeReport_IsAccepted()
    {
        var result = await ReadAsync(Body(("screenshot", "image/png", Png), ("report", "application/json", Encoding.UTF8.GetBytes(Json))));

        Assert.Null(result.Refusal);
        Assert.Equal(Png, result.Upload!.Screenshot);
    }

    [Fact]
    public async Task MissingStates_BecomeEmptyObjects()
    {
        var json = Json.Replace("\"jsState\":{\"a\":1},\"dotnetState\":{\"b\":2}", "\"x\":1", StringComparison.Ordinal);
        var result = await ReadAsync(Body(("report", "application/json", Encoding.UTF8.GetBytes(json))));

        Assert.Equal("{}", result.Upload!.JsStateJson);
        Assert.Equal("{}", result.Upload.DotnetStateJson);
    }

    [Theory]
    [InlineData("report-missing")]
    [InlineData("report-twice")]
    [InlineData("screenshot-twice")]
    [InlineData("unknown-part")]
    [InlineData("report-wrong-type")]
    public async Task BadStructure_Is400(string scenario)
    {
        var report = ("report", "application/json", Encoding.UTF8.GetBytes(Json));
        var body = scenario switch
        {
            "report-missing" => Body(("screenshot", "image/png", Png)),
            "report-twice" => Body(report, report),
            "screenshot-twice" => Body(report, ("screenshot", "image/png", Png), ("screenshot", "image/png", Png)),
            "unknown-part" => Body(report, ("extra", "text/plain", "x"u8.ToArray())),
            _ => Body(("report", "text/plain", Encoding.UTF8.GetBytes(Json)))
        };

        var result = await ReadAsync(body);

        Assert.Equal(StatusCodes.Status400BadRequest, result.Refusal!.StatusCode);
    }

    [Fact]
    public async Task ReportPartOverItsLimit_Is413()
    {
        var big = Encoding.UTF8.GetBytes(Json.Replace("it breaks", new string('x', BugReportLimits.MaxReportJsonBytes), StringComparison.Ordinal));
        var result = await ReadAsync(Body(("report", "application/json", big)));

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, result.Refusal!.StatusCode);
    }

    [Fact]
    public async Task DeclaredLengthOverTheLimit_Is413_BeforeTheBodyIsRead()
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "multipart/form-data; boundary=b";
        context.Request.ContentLength = BugReportLimits.MaxRequestBytes + 1;
        context.Request.Body = new ThrowingStream();

        var result = await BugReportUploadReader.ReadAsync(context.Request, CancellationToken.None);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, result.Refusal!.StatusCode);
    }

    [Fact]
    public async Task ScreenshotThatIsNotAPng_IsRefusedFromItsFirstBytes_WithoutReadingTheRest()
    {
        var notPng = new byte[200];
        Array.Fill(notPng, (byte)'A');
        var result = await ReadAsync(Body(("report", "application/json", Encoding.UTF8.GetBytes(Json)), ("screenshot", "image/png", notPng)));

        Assert.Equal(StatusCodes.Status400BadRequest, result.Refusal!.StatusCode);
    }

    private static async Task<BugReportUploadResult> ReadAsync((string ContentType, byte[] Body) multipart)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = multipart.ContentType;
        context.Request.Body = new MemoryStream(multipart.Body);
        context.Request.ContentLength = multipart.Body.Length;
        return await BugReportUploadReader.ReadAsync(context.Request, CancellationToken.None);
    }

    private static (string ContentType, byte[] Body) Body(params (string Name, string ContentType, byte[] Data)[] parts)
    {
        const string boundary = "----test-boundary-1234";
        using var stream = new MemoryStream();
        foreach (var (name, contentType, data) in parts)
        {
            Write(stream, $"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"{(name == "screenshot" ? "; filename=\"s.png\"" : "")}\r\nContent-Type: {contentType}\r\n\r\n");
            stream.Write(data);
            Write(stream, "\r\n");
        }
        Write(stream, $"--{boundary}--\r\n");
        return ($"multipart/form-data; boundary=\"{boundary}\"", stream.ToArray());
    }

    private static void Write(Stream stream, string text) => stream.Write(Encoding.ASCII.GetBytes(text));

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("The body must not be read.");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
