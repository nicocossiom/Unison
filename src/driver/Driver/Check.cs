using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Unison.Driver;

/// <summary>A check of <see cref="Check"/> that did not hold: the test fails with what was expected and what there was.</summary>
public sealed class CheckFailedException(string message, bool now = false) : Exception(message)
{
    /// <summary>
    /// Whether it ends a wait at once (<see cref="Check.FailNow"/>): a wait tries again after any other failure, until its
    /// time runs out.
    /// </summary>
    public bool Now { get; } = now;
}

/// <summary>
/// Checks of values a test read: each throws <see cref="CheckFailedException"/> saying what was expected and what there
/// was, and the test fails with it. For what a control shows, <see cref="AppUi.Expect(string)"/> waits instead; for a
/// value that changes, <see cref="AutomationSession.WaitUntilAsync(Func{System.Threading.Tasks.Task}, string, TimeSpan?, System.Threading.CancellationToken)"/>
/// repeats checks until they hold.
/// </summary>
public static class Check
{
    /// <summary>Fails, with this message.</summary>
    public static void Fail(string message) => throw new CheckFailedException(message);

    /// <summary>
    /// Fails with this message, and ends a wait it is in at once instead of trying again: for what will not get better,
    /// such as an error the app showed while the test waits for it to log in.
    /// </summary>
    public static void FailNow(string message) => throw new CheckFailedException(message, now: true);

    /// <summary>It is true.</summary>
    public static void True(bool condition, string? message = null, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            Fail(message ?? $"Expected {expression} to be true.");
    }

    /// <summary>It is false.</summary>
    public static void False(
        bool condition,
        string? message = null,
        [CallerArgumentExpression(nameof(condition))] string? expression = null
    )
    {
        if (condition)
            Fail(message ?? $"Expected {expression} to be false.");
    }

    /// <summary>They are equal; collections (other than text) when they have the same items in the same order.</summary>
    public static void Equal<T>(
        T expected,
        T actual,
        string? message = null,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
    {
        if (expected is IEnumerable wanted and not string && actual is IEnumerable got and not string)
        {
            List<object?> wantedItems = [.. wanted.Cast<object?>()];
            List<object?> gotItems = [.. got.Cast<object?>()];
            if (!wantedItems.SequenceEqual(gotItems))
                Fail(message ?? $"Expected {expression} to be [{List(wantedItems)}]; it is [{List(gotItems)}].");
            return;
        }
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            Fail(message ?? $"Expected {expression} to be {Show(expected)}; it is {Show(actual)}.");
    }

    /// <summary>They are equal within a tolerance.</summary>
    public static void Equal(
        double expected,
        double actual,
        double tolerance,
        string? message = null,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
    {
        if (Math.Abs(expected - actual) > tolerance)
            Fail(message ?? FormattableString.Invariant($"Expected {expression} to be {expected} ± {tolerance}; it is {actual}."));
    }

    /// <summary>They are not equal.</summary>
    public static void NotEqual<T>(
        T unexpected,
        T actual,
        string? message = null,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
    {
        if (EqualityComparer<T>.Default.Equals(unexpected, actual))
            Fail(message ?? $"Expected {expression} not to be {Show(unexpected)}.");
    }

    /// <summary>It is null.</summary>
    public static void Null(object? value, string? message = null, [CallerArgumentExpression(nameof(value))] string? expression = null)
    {
        if (value is not null)
            Fail(message ?? $"Expected {expression} to be null; it is {Show(value)}.");
    }

    /// <summary>It is not null; the value, for using it.</summary>
    public static T NotNull<T>(T? value, string? message = null, [CallerArgumentExpression(nameof(value))] string? expression = null)
        where T : class => value ?? throw new CheckFailedException(message ?? $"Expected {expression} not to be null.");

    /// <summary>It has a value (a <c>Rectangle?</c>, an <c>int?</c>); the value, for using it.</summary>
    public static T NotNull<T>(T? value, string? message = null, [CallerArgumentExpression(nameof(value))] string? expression = null)
        where T : struct => value ?? throw new CheckFailedException(message ?? $"Expected {expression} not to be null.");

    /// <summary>It is between two values, both included.</summary>
    public static void InRange<T>(
        T actual,
        T low,
        T high,
        string? message = null,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
        where T : IComparable<T>
    {
        if (actual.CompareTo(low) < 0 || actual.CompareTo(high) > 0)
            Fail(message ?? $"Expected {expression} to be from {Show(low)} to {Show(high)}; it is {Show(actual)}.");
    }

    /// <summary>The text contains this.</summary>
    public static void Contains(
        string expected,
        string? actual,
        StringComparison comparison = StringComparison.Ordinal,
        string? message = null,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
    {
        if (actual is null || actual.IndexOf(expected, comparison) < 0)
            Fail(message ?? $"Expected {expression} to contain {Show(expected)}; it is {Show(actual)}.");
    }

    /// <summary>The text does not contain this.</summary>
    public static void DoesNotContain(
        string unexpected,
        string? actual,
        StringComparison comparison = StringComparison.Ordinal,
        string? message = null,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
    {
        if (actual is not null && actual.IndexOf(unexpected, comparison) >= 0)
            Fail(message ?? $"Expected {expression} not to contain {Show(unexpected)}; it is {Show(actual)}.");
    }

    /// <summary>The text starts with this.</summary>
    public static void StartsWith(
        string expected,
        string? actual,
        string? message = null,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
    {
        if (actual is null || !actual.StartsWith(expected, StringComparison.Ordinal))
            Fail(message ?? $"Expected {expression} to start with {Show(expected)}; it is {Show(actual)}.");
    }

    /// <summary>The text ends with this.</summary>
    public static void EndsWith(
        string expected,
        string? actual,
        string? message = null,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
    {
        if (actual is null || !actual.EndsWith(expected, StringComparison.Ordinal))
            Fail(message ?? $"Expected {expression} to end with {Show(expected)}; it is {Show(actual)}.");
    }

    /// <summary>The text matches this regular expression.</summary>
    public static void Matches(
        string pattern,
        string? actual,
        string? message = null,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
    {
        if (actual is null || !Regex.IsMatch(actual, pattern))
            Fail(message ?? $"Expected {expression} to match /{pattern}/; it is {Show(actual)}.");
    }

    /// <summary>The collection has this item.</summary>
    public static void Contains<T>(
        T expected,
        IEnumerable<T> collection,
        string? message = null,
        [CallerArgumentExpression(nameof(collection))] string? expression = null
    )
    {
        List<T> items = [.. collection];
        if (!items.Contains(expected))
            Fail(message ?? $"Expected {expression} to contain {Show(expected)}; it has [{List(items)}].");
    }

    /// <summary>The collection does not have this item.</summary>
    public static void DoesNotContain<T>(
        T unexpected,
        IEnumerable<T> collection,
        string? message = null,
        [CallerArgumentExpression(nameof(collection))] string? expression = null
    )
    {
        List<T> items = [.. collection];
        if (items.Contains(unexpected))
            Fail(message ?? $"Expected {expression} not to contain {Show(unexpected)}; it has [{List(items)}].");
    }

    /// <summary>An item of the collection matches; the first that does.</summary>
    public static T Contains<T>(
        IEnumerable<T> collection,
        Func<T, bool> match,
        string? message = null,
        [CallerArgumentExpression(nameof(match))] string? expression = null
    )
    {
        List<T> items = [.. collection];
        foreach (T item in items)
        {
            if (match(item))
                return item;
        }
        throw new CheckFailedException(message ?? $"Expected an item where {expression}; there are [{List(items)}].");
    }

    /// <summary>No item of the collection matches.</summary>
    public static void DoesNotContain<T>(
        IEnumerable<T> collection,
        Func<T, bool> match,
        string? message = null,
        [CallerArgumentExpression(nameof(match))] string? expression = null
    )
    {
        List<T> matching = [.. collection.Where(match)];
        if (matching.Count > 0)
            Fail(message ?? $"Expected no item where {expression}; there are [{List(matching)}].");
    }

    /// <summary>The collection is empty.</summary>
    public static void Empty(
        IEnumerable collection,
        string? message = null,
        [CallerArgumentExpression(nameof(collection))] string? expression = null
    )
    {
        List<object?> items = [.. collection.Cast<object?>()];
        if (items.Count > 0)
            Fail(message ?? $"Expected {expression} to be empty; it has [{List(items)}].");
    }

    /// <summary>The collection is not empty.</summary>
    public static void NotEmpty(
        IEnumerable collection,
        string? message = null,
        [CallerArgumentExpression(nameof(collection))] string? expression = null
    )
    {
        if (!collection.Cast<object?>().Any())
            Fail(message ?? $"Expected {expression} not to be empty.");
    }

    /// <summary>The collection has exactly one item; that item.</summary>
    public static T Single<T>(
        IEnumerable<T> collection,
        string? message = null,
        [CallerArgumentExpression(nameof(collection))] string? expression = null
    )
    {
        List<T> items = [.. collection];
        if (items.Count != 1)
            Fail(message ?? $"Expected {expression} to have one item; it has {items.Count}: [{List(items)}].");
        return items[0];
    }

    /// <summary>Exactly one item of the collection matches; that item.</summary>
    public static T Single<T>(
        IEnumerable<T> collection,
        Func<T, bool> match,
        string? message = null,
        [CallerArgumentExpression(nameof(match))] string? expression = null
    )
    {
        List<T> matching = [.. collection.Where(match)];
        if (matching.Count != 1)
            Fail(message ?? $"Expected one item where {expression}; there are {matching.Count}: [{List(matching)}].");
        return matching[0];
    }

    /// <summary>Every item passes the checks given.</summary>
    public static void All<T>(IEnumerable<T> collection, Action<T> check)
    {
        int index = 0;
        foreach (T item in collection)
        {
            try
            {
                check(item);
            }
            catch (CheckFailedException failed)
            {
                Fail($"Item {index} ({Show(item)}): {failed.Message}");
            }
            index++;
        }
    }

    /// <summary>A value as a failure shows it: text quoted, numbers in the invariant culture, a collection's items.</summary>
    internal static string Show(object? value) =>
        value switch
        {
            null => "null",
            string text => "\"" + (text.Length > 200 ? text.Substring(0, 200) + "…" : text) + "\"",
            IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            System.Collections.IEnumerable items => "[" + List(items.Cast<object?>().ToList()) + "]",
            _ => value.ToString() ?? "",
        };

    private static string List<T>(IReadOnlyList<T> items) =>
        string.Join(", ", items.Take(10).Select(item => Show(item))) + (items.Count > 10 ? $", … ({items.Count} in all)" : "");
}
