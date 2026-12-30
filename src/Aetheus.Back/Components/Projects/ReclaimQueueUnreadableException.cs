// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>The stored « Libérer la place » queue cannot be read back; <see cref="Value"/> is what is stored.</summary>
public sealed class ReclaimQueueUnreadableException(string value, Exception? innerException)
    : Exception("The stored space reclaim queue is unreadable.", innerException)
{
    public string Value { get; } = value;
}
