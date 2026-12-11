using System;
using System.Diagnostics.CodeAnalysis;

namespace Kiota.Builder;

/// <summary>A loader-authored diagnostic safe to propagate through the parser boundary.</summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "A safe diagnostic requires a message and must not carry an untrusted inner exception.")]
internal sealed class ExternalReferenceLoadException(string message) : InvalidOperationException(message);
