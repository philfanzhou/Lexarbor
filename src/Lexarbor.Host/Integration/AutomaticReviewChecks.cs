using System.Text.RegularExpressions;
using Lexarbor.Domain.Models;

namespace Lexarbor.Host.Integration;

internal static class AutomaticReviewChecks
{
    // An unsafe approval is an invalid supplier answer. Only the reviewer can issue a rejection.
    internal static bool SuspectApproval(MeaningSubmission submission, string verdict, string? pos, string? meaning, string? comment)
    {
        var word = submission.Word;
        if (word.Any(c => c is >= '\u2190' and <= '\u21ff' or '➜' or '➡' or '=' or '<' or '>' or '＿' or '_')
            || word.Contains("...", StringComparison.Ordinal) || word.Contains('…') || !Balanced(word)
            || Regex.IsMatch(word, @"(?:^|\s)(?:n|v|adj|adv|prep|vt|vi|pron)\.(?:\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return true;

        // A reviewer can accidentally approve while explaining a spelling correction or a reordered phrase.
        if (comment != null)
        {
            var tokens = Tokens(word);
            var suggested = Tokens(comment);
            if (tokens.Any(t => t.Length >= 5 && suggested.Any(s => NearSpelling(t, s)))) return true;
            for (var i = 0; tokens.Length > 1 && i + tokens.Length <= suggested.Length; i++)
            {
                var sequence = suggested.AsSpan(i, tokens.Length);
                if (!sequence.SequenceEqual(tokens) && sequence.ToArray().Order().SequenceEqual(tokens.Order())) return true;
            }
        }
        if (verdict != "revise" || !word.Contains(' ') || meaning == submission.Meaning) return false;
        if (submission.PartOfSpeech != null && pos != null &&
            !string.Equals(submission.PartOfSpeech.TrimEnd('.'), pos.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)) return true;
        // A Chinese object moved to the front of a replacement gloss can signal a reversed verb phrase.
        var original = submission.Meaning.Trim();
        return original.Length >= 3 && meaning is { Length: >= 3 } && original[^2..].All(c => c is >= '\u4e00' and <= '\u9fff')
            && meaning.StartsWith(original[^2..], StringComparison.Ordinal) && !original.StartsWith(original[^2..], StringComparison.Ordinal);
    }

    private static string[] Tokens(string value) =>
        Regex.Matches(value.ToLowerInvariant(), "[a-z]+").Select(m => m.Value).ToArray();

    private static bool NearSpelling(string word, string suggestion)
    {
        if (word == suggestion || Math.Abs(word.Length - suggestion.Length) > 1) return false;
        if (word.Length > suggestion.Length) (word, suggestion) = (suggestion, word);
        var i = 0;
        while (i < word.Length && word[i] == suggestion[i]) i++;
        if (word.Length != suggestion.Length) return word.AsSpan(i).SequenceEqual(suggestion.AsSpan(i + 1));
        return word.AsSpan(i + 1).SequenceEqual(suggestion.AsSpan(i + 1))
            || i + 1 < word.Length && word[i] == suggestion[i + 1] && word[i + 1] == suggestion[i]
                && word.AsSpan(i + 2).SequenceEqual(suggestion.AsSpan(i + 2));
    }

    private static bool Balanced(string word)
    {
        var expected = new Stack<char>();
        foreach (var c in word)
        {
            if (c is '(' or '[' or '{' or '（')
                expected.Push(c switch { '(' => ')', '[' => ']', '{' => '}', _ => '）' });
            else if (c is ')' or ']' or '}' or '）' && (!expected.TryPop(out var closing) || closing != c)) return false;
        }
        return expected.Count == 0;
    }
}
