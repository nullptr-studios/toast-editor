/**
 * @file FuzzyMatcher.cs
 * @author Xein
 * @date 20 Nov 2026
 * @brief The search matching every filter box in the editor uses: substring first, then in-order subsequence
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;

namespace editor.Components.Elements;

/**
 * @brief Case-insensitive fuzzy matching with a per-character highlight mask
 *
 * A query matches if, in order of preference: the trimmed query is a substring, the query with
 * whitespace removed is a substring, or every character of the whitespace-free query appears in order.
 * So "mesh rend" and "mshrnd" both find "MeshRenderer". There's no scoring; callers keep their own
 * order. Use this rather than rolling your own so every search box in the editor agrees, and pair it
 * with TextHighlight to show the match.
 *
 * @code
 * var hits = names.Where(n => FuzzyMatcher.Matches(n, query));
 * @endcode
 * @ingroup editor_components
 */
public static class FuzzyMatcher {
	/**
	 * @param text   Candidate
	 * @param query  Search text
	 * @return True if Match() finds anything, a blank query matches everything
	 */
	public static bool Matches(string text, string query) {
		return Match(text, query) is not null;
	}

	/**
	 * @brief Matches @p query against @p text and marks which characters matched
	 * @param text Candidate string
	 * @param query Search text; leading and trailing whitespace is ignored
	 * @return One bool per character of @p text, or null when there's no match; a blank query gives an all-false mask
	 */
	public static bool[]? Match(string text, string query) {
		var mask = new bool[text.Length];
		var raw = query.Trim();
		if (raw.Length == 0) return mask;

		// Try the cheap, readable matches first: the query as typed, then with spaces squeezed out
		// ("mesh rend" against "MeshRenderer"). Either gives one contiguous highlight.
		if (Mark(mask, text.IndexOf(raw, StringComparison.OrdinalIgnoreCase), raw.Length)) return mask;

		var compact = raw.Replace(" ", "").Replace("\t", "");
		if (compact.Length == 0) return mask;
		if (Mark(mask, text.IndexOf(compact, StringComparison.OrdinalIgnoreCase), compact.Length)) return mask;

		// Subsequence: walk forward greedily to find where the last query character lands. Greedy
		// forward matching finds a match if one exists but spreads highlights to the left, so...
		var end = -1;
		var next = 0;
		for (var i = 0; i < text.Length && next < compact.Length; i++)
			if (Same(text[i], compact[next])) {
				next++;
				end = i;
			}

		if (next < compact.Length) return null;

		// ...walk back from that end point matching the query in reverse. This pulls the highlighted
		// characters as close to each other as possible, which reads better ("Renderer" rather than
		// scattered letters from the start of the name).
		var back = compact.Length - 1;
		for (var i = end; i >= 0 && back >= 0; i--)
			if (Same(text[i], compact[back])) {
				mask[i] = true;
				back--;
			}

		return mask;
	}

	/**
	 * @param text   Candidate
	 * @param query  Search text
	 * @return Runs of matched and unmatched text for TextHighlight to render, or null on no match
	 */
	public static List<TextSegment>? Segments(string text, string query) {
		if (Match(text, query) is not { } mask) return null;
		return Split(text, mask);
	}

	/**
	 * @brief Groups consecutive characters with the same mask value
	 * @param text  Source text
	 * @param mask  Same length as @p text
	 * @return Segments in order; one unhighlighted segment for empty text
	 */
	public static List<TextSegment> Split(string text, bool[] mask) {
		var segments = new List<TextSegment>(3);
		var start = 0;
		for (var i = 1; i <= text.Length; i++) {
			if (i < text.Length && mask[i] == mask[start]) continue;
			segments.Add(new TextSegment(text[start..i], mask[start]));
			start = i;
		}

		if (segments.Count == 0) segments.Add(new TextSegment(text, false));
		return segments;
	}

	/**
	 * @brief Sets @p length entries from @p at
	 * @param mask    Mask to fill
	 * @param at      Start index, or -1 for "not found"
	 * @param length  Run length
	 * @return False when @p at is -1
	 */
	private static bool Mark(bool[] mask, int at, int length) {
		if (at < 0) return false;
		for (var i = at; i < at + length; i++) mask[i] = true;
		return true;
	}

	/**
	 * @param a  First char
	 * @param b  Second char
	 * @return True if equal ignoring case (invariant)
	 */
	private static bool Same(char a, char b) {
		return char.ToLowerInvariant(a) == char.ToLowerInvariant(b);
	}
}
