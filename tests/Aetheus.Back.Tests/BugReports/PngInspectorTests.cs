// SPDX-License-Identifier: EUPL-1.2
using System.Buffers.Binary;
using Aetheus.Back.Components.BugReports;

namespace Aetheus.Back.Tests.BugReports;

public sealed class PngInspectorTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    [Fact]
    public void ARealPng_IsAccepted() => Assert.Null(PngInspector.Inspect(Png));

    [Theory]
    [InlineData(8192u, 4096u, true)]
    [InlineData(8193u, 10u, false)]
    [InlineData(10u, 8193u, false)]
    [InlineData(7000u, 7000u, false)]
    [InlineData(0u, 10u, false)]
    public void Dimensions_AreBounded(uint width, uint height, bool accepted)
    {
        var png = (byte[])Png.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20, 4), height);

        Assert.Equal(accepted, PngInspector.Inspect(png) is null);
    }

    [Fact]
    public void WrongSignature_Truncation_AndMissingClosingChunk_AreRefused()
    {
        var wrongSignature = (byte[])Png.Clone();
        wrongSignature[1] = (byte)'X';
        var noEnd = (byte[])Png.Clone();
        noEnd[^6] = 0;

        Assert.NotNull(PngInspector.Inspect(wrongSignature));
        Assert.NotNull(PngInspector.Inspect(Png[..30]));
        Assert.NotNull(PngInspector.Inspect(Png[..^4]));
        Assert.NotNull(PngInspector.Inspect(noEnd));
        Assert.NotNull(PngInspector.Inspect([]));
    }
}
