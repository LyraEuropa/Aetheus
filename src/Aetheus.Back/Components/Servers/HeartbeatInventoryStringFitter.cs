// SPDX-License-Identifier: EUPL-1.2
using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Reflection;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// Fits the inventory strings of a heartbeat to their declared length limit (<see cref="StringLengthAttribute"/> or
/// <see cref="MaxLengthAttribute"/>) instead of letting one overlong value refuse the whole heartbeat. Incident
/// 2026-12-11: agent 1.7.19 sent a 600+ character `docker compose ls` ConfigFiles list, every heartbeat got a 400 and
/// the server stayed Offline, and that agent could not self-update while its heartbeats were refused.
/// <para>Only the inventory sections are walked (the heartbeat's nested objects and their lists, Docker, Apache,
/// Mail, ...): the heartbeat's own fields (agent session, version, ...) are identity, never trimmed. An overlong value
/// keeps its first <c>limit - 1</c> characters followed by <see cref="Marker"/>, so it ends exactly at the limit and
/// reads as cut in the UI. The limit itself stays: every string still carries its <c>[StringLength]</c>, and the
/// request is validated again after the fit.</para>
/// </summary>
internal static class HeartbeatInventoryStringFitter
{
    /// <summary>Ends a trimmed value, in place of its last kept character.</summary>
    internal const string Marker = "…";

    // The heartbeat is a tree of shared DTOs a few levels deep; the bound only stops a pathological graph.
    private const int MaxDepth = 16;

    private static readonly Assembly SharedAssembly = typeof(ServerHeartbeatDto).Assembly;
    private static readonly ConcurrentDictionary<Type, TypeShape> Shapes = new();

    /// <summary>Trims every overlong inventory string of <paramref name="heartbeat"/> in place and returns the paths
    /// of the trimmed fields (as model-state keys, "Docker.ComposeStacks[7].ConfigFile"), never their values.</summary>
    internal static List<string> FitInventory(ServerHeartbeatDto heartbeat)
    {
        var trimmed = new List<string>();
        foreach (var child in ShapeOf(typeof(ServerHeartbeatDto)).Children)
            Visit(child.GetValue(heartbeat), child.Name, 1, trimmed);
        return trimmed;
    }

    /// <summary>The first <c>maxLength - 1</c> characters then <see cref="Marker"/>; never splits a surrogate pair.</summary>
    internal static string Fit(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        if (maxLength < 2) return value[..maxLength];
        var keep = maxLength - Marker.Length;
        if (char.IsHighSurrogate(value[keep - 1])) keep--;
        return string.Concat(value.AsSpan(0, keep), Marker);
    }

    private static void Visit(object? node, string path, int depth, List<string> trimmed)
    {
        if (node is null || depth > MaxDepth) return;
        if (node is IList list)
        {
            for (var i = 0; i < list.Count; i++)
                Visit(list[i], $"{path}[{i}]", depth + 1, trimmed);
            return;
        }

        var shape = ShapeOf(node.GetType());
        foreach (var (property, maxLength) in shape.LimitedStrings)
        {
            if (property.GetValue(node) is not string value || value.Length <= maxLength) continue;
            property.SetValue(node, Fit(value, maxLength));
            trimmed.Add($"{path}.{property.Name}");
        }
        foreach (var child in shape.Children)
            Visit(child.GetValue(node), $"{path}.{child.Name}", depth + 1, trimmed);
    }

    private static TypeShape ShapeOf(Type type) => Shapes.GetOrAdd(type, static t =>
    {
        if (!IsSharedDto(t)) return TypeShape.Empty;
        var limited = new List<(PropertyInfo, int)>();
        var children = new List<PropertyInfo>();
        foreach (var property in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
            if (property.PropertyType == typeof(string))
            {
                var maxLength = property.GetCustomAttribute<StringLengthAttribute>()?.MaximumLength
                    ?? property.GetCustomAttribute<MaxLengthAttribute>()?.Length;
                if (maxLength is > 0 && property.CanWrite) limited.Add((property, maxLength.Value));
            }
            else if (IsSharedDto(property.PropertyType) || IsListOfSharedDto(property.PropertyType))
            {
                children.Add(property);
            }
        }
        return new TypeShape(limited, children);
    });

    private static bool IsSharedDto(Type type) => type.IsClass && type.Assembly == SharedAssembly;

    private static bool IsListOfSharedDto(Type type) =>
        typeof(IList).IsAssignableFrom(type)
        && type.IsGenericType
        && type.GetGenericArguments() is [var element]
        && IsSharedDto(element);

    private sealed record TypeShape(IReadOnlyList<(PropertyInfo Property, int MaxLength)> LimitedStrings, IReadOnlyList<PropertyInfo> Children)
    {
        public static readonly TypeShape Empty = new([], []);
    }
}
