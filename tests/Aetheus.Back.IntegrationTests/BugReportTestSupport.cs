// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>What the bug report integration tests share: projects, a valid PNG, and the multipart request of the contract.</summary>
internal static class BugReportTestSupport
{
    /// <summary>A real 1x1 PNG (signature, IHDR, IDAT, IEND).</summary>
    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    public sealed record SeededProject(int OrganizationId, int ProjectId);

    public static async Task<SeededProject> SeedProjectAsync(AetheusWebApplicationFactory factory, string label)
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var organization = new Organization { Name = $"bug-{label}-{Guid.NewGuid():N}", Slug = $"b{label}{Guid.NewGuid():N}"[..20] };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(ct);
        var project = new Project { Name = $"bug-{label}-{Guid.NewGuid():N}", OrganizationId = organization.Id, DefaultBranch = "main" };
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);
        return new SeededProject(organization.Id, project.Id);
    }

    /// <summary>Generates a key through the real API, as a project administrator does, and returns its id and plaintext.</summary>
    public static async Task<(int Id, string Plaintext)> CreateKeyAsync(HttpClient admin, int projectId, string name = "site")
    {
        var response = await admin.PostAsJsonAsync($"/api/projects/{projectId}/bug-report-keys",
            new CreateBugReportKeyRequest { Name = name }, TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<CreatedBugReportKeyDto>(
            IntegrationJsonOptions.Default, TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        return (created.Key.Id, created.PlaintextKey);
    }

    public static string ReportJson(Guid reportId, string description = "The save button does nothing", object? jsState = null) =>
        JsonSerializer.Serialize(new
        {
            reportId,
            createdAt = "2026-12-18T10:15:30Z",
            appName = "storefront",
            appVersion = "1.4.2",
            environment = "production",
            user = new { id = "u-42", name = "Alice Martin", roles = new[] { "Editor", "Admin" } },
            page = new { url = "https://shop.example.test/cart?step=2", title = "Cart" },
            description,
            voiceTranscript = "the button is dead",
            jsState = jsState ?? new { route = "/cart", errors = new[] { "TypeError: x is undefined" } },
            dotnetState = new { components = new[] { "CartPage" }, culture = "fr-FR" }
        });

    /// <summary>The multipart request of the contract; <paramref name="reportJson"/> null leaves the report part out.</summary>
    public static HttpRequestMessage Request(string? key, string? reportJson, byte[]? screenshot = null, string screenshotType = "image/png")
    {
        var content = new MultipartFormDataContent();
        if (reportJson is not null)
        {
            var report = new StringContent(reportJson, Encoding.UTF8, "application/json");
            content.Add(report, "report");
        }
        if (screenshot is not null)
        {
            var image = new ByteArrayContent(screenshot);
            image.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(screenshotType);
            content.Add(image, "screenshot", "screenshot.png");
        }
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/bug-reports") { Content = content };
        if (key is not null)
            request.Headers.Add("X-Bug-Report-Key", key);
        return request;
    }

    /// <summary>A PNG header announcing the given size (the body is not a decodable image: the endpoint reads only its header).</summary>
    public static byte[] PngWithSize(uint width, uint height)
    {
        var png = (byte[])Png.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16, 4), width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20, 4), height);
        return png;
    }

    public static async Task<int> ReadIdAsync(HttpResponseMessage response)
    {
        var result = await response.Content.ReadFromJsonAsync<BugReportIngestResultDto>(
            IntegrationJsonOptions.Default, TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        return result.Id;
    }
}
