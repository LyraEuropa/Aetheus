// SPDX-License-Identifier: EUPL-1.2
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;

namespace Aetheus.Telemetry.Tests;

/// <summary>TEL-141: every instrument of ASP.NET Core that times something is classified below. One that a .NET upgrade
/// adds, renames or removes turns this red: decide then whether it times a route, a page or the policy of an endpoint,
/// or tells the result of a password or code check (<see cref="ExportedContent"/>), and update the README.</summary>
public sealed partial class FrameworkDurationInstrumentsTests
{
    /// <summary>The meter of each instrument, and whether it is sent with the response times on, then off.</summary>
    private static readonly Dictionary<string, (string Meter, bool On, bool Off)> Classified = new(StringComparer.Ordinal)
    {
        ["http.server.request.duration"] = ("Microsoft.AspNetCore.Hosting", true, false),
        ["aspnetcore.components.handle_event.duration"] = ("Microsoft.AspNetCore.Components", true, false),
        ["aspnetcore.components.update_parameters.duration"] = ("Microsoft.AspNetCore.Components.Lifecycle", true, false),
        ["aspnetcore.components.render_diff.duration"] = ("Microsoft.AspNetCore.Components.Lifecycle", true, false),
        ["aspnetcore.rate_limiting.request.time_in_queue"] = ("Microsoft.AspNetCore.RateLimiting", true, false),
        ["aspnetcore.rate_limiting.request_lease.duration"] = ("Microsoft.AspNetCore.RateLimiting", true, false),
        // A connection, a circuit: no route, page or policy.
        ["aspnetcore.components.circuit.duration"] = ("Microsoft.AspNetCore.Components.Server.Circuits", true, true),
        ["kestrel.connection.duration"] = ("Microsoft.AspNetCore.Server.Kestrel", true, true),
        ["kestrel.tls_handshake.duration"] = ("Microsoft.AspNetCore.Server.Kestrel", true, true),
        ["signalr.server.connection.duration"] = ("Microsoft.AspNetCore.Http.Connections", true, true),
        // Sign-in: never what tells the result of a check.
        ["aspnetcore.identity.user.create.duration"] = ("Microsoft.AspNetCore.Identity", true, true),
        ["aspnetcore.identity.user.delete.duration"] = ("Microsoft.AspNetCore.Identity", true, true),
        ["aspnetcore.identity.user.update.duration"] = ("Microsoft.AspNetCore.Identity", false, false),
        ["aspnetcore.identity.sign_in.authenticate.duration"] = ("Microsoft.AspNetCore.Identity", false, false),
        ["aspnetcore.authentication.authenticate.duration"] = ("Microsoft.AspNetCore.Authentication", false, false),
    };

    [Fact]
    public void EveryDurationInstrumentOfTheSharedFramework_IsClassified()
    {
        var folder = Path.GetDirectoryName(typeof(WebApplication).Assembly.Location)!;
        var found = Directory.EnumerateFiles(folder, "*.dll").SelectMany(DurationNames).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(Classified.Keys.Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryDurationInstrument_IsSentAsClassified() =>
        Assert.All(Classified, instrument =>
        {
            Assert.Equal(instrument.Value.On, ExportedContent.IsSent(instrument.Value.Meter, instrument.Key, "s", performance: true));
            Assert.Equal(instrument.Value.Off, ExportedContent.IsSent(instrument.Value.Meter, instrument.Key, "s", performance: false));
        });

    /// <summary>The instrument names among the string literals of an assembly.</summary>
    private static List<string> DurationNames(string path)
    {
        using var file = File.OpenRead(path);
        using var image = new PEReader(file);
        var names = new List<string>();
        if (!image.HasMetadata)
            return names;
        var reader = image.GetMetadataReader();
        // The first byte of the heap is its empty entry.
        if (reader.GetHeapSize(HeapIndex.UserString) <= 1)
            return names;
        for (var literal = MetadataTokens.UserStringHandle(1); !literal.IsNil; literal = reader.GetNextHandle(literal))
        {
            var text = reader.GetUserString(literal);
            if (DurationName().IsMatch(text))
                names.Add(text);
        }
        return names;
    }

    [GeneratedRegex(@"^[a-z0-9_]+(\.[a-z0-9_]+)*\.(duration|time_in_queue)$", RegexOptions.CultureInvariant)]
    private static partial Regex DurationName();
}
