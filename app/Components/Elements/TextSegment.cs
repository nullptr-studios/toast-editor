/**
 * @file TextSegment.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief A run of text that is or isn't part of a search match
 * @ingroup editor_components
 */

namespace editor.Components.Elements;

/**
 * @brief One piece of a name split by FuzzyMatcher.Segments(), bound by pickers and trees to draw matches in Red
 * @param Text The characters in this run
 * @param IsHighlighted True if they matched the query
 * @return The segment (doxygen reads positional records as functions)
 * @ingroup editor_components
 */
public record TextSegment(string Text, bool IsHighlighted);
