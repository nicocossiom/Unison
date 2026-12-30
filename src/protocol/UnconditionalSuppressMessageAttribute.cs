namespace System.Diagnostics.CodeAnalysis;

/// <summary>
/// Tells the trimmer and the compiler ahead of time that a warning of theirs does not apply, as .NET's own attribute
/// does; netstandard2.0 lacks it, and they read it by its name.
/// </summary>
[AttributeUsage(AttributeTargets.All, Inherited = false, AllowMultiple = true)]
internal sealed class UnconditionalSuppressMessageAttribute(string category, string checkId) : Attribute
{
    public string Category { get; } = category;

    public string CheckId { get; } = checkId;

    public string? Justification { get; set; }
}
