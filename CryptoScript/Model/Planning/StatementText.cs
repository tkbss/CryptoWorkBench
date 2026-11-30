namespace CryptoScript.Model.Planning;

/// <summary>Immutable UTF-16 snapshot with random access and regional text extraction.</summary>
public sealed class StatementText(int length, Func<int, char> character, Func<int, int, string> slice)
{
    public int Length { get; } = length;
    public char this[int index] => character(index);
    internal string Substring(int offset, int count) => slice(offset, count);
    public static implicit operator StatementText(string text) => new(text.Length, i => text[i], text.Substring);
}
