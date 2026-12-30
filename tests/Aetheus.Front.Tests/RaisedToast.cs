// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Tests;

/// <summary>One toast as NotifyHelper was asked for it: its severity, summary and detail
/// (read back by <see cref="LyraToastAssertions"/>).</summary>
internal readonly record struct RaisedToast(LyraSeverity Severity, string Summary, string Detail);
