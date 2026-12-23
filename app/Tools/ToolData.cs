/**
 * @file ToolData.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Data records a tool view model hands to the tool kit's templates: rows, bars, verdicts, stats
 * @ingroup editor_tools
 */

using System;
using System.Globalization;

namespace editor.Tools;

/**
 * @brief How a number reads: fine, worth a look, or a problem; info and Accent only color
 * @ingroup editor_tools
 */
public enum Level {
	None,
	Muted,
	Good,
	Warn,
	Bad,
	Info,
	Accent
}

/**
 * @brief Helpers that pick a Level from thresholds
 * @ingroup editor_tools
 */
public static class Levels {
	/**
	 * @brief Bad above @p badFrom, Warn above @p warnFrom, otherwise @p ok
	 *
	 * @code
	 * var level = Levels.Of(frameMs, warnFrom: 8.0, badFrom: 16.6);
	 * @endcode
	 *
	 * @param value     Measured value
	 * @param warnFrom  Exclusive warn threshold
	 * @param badFrom   Exclusive bad threshold; should be above @p warnFrom
	 * @param ok        Level below both, Good by default
	 * @return The level
	 */
	public static Level Of(double value, double warnFrom, double badFrom, Level ok = Level.Good) =>
		value > badFrom ? Level.Bad : value > warnFrom ? Level.Warn : ok;

	/**
	 * @brief Bad if @p bad, else Warn if @p warn, else @p ok
	 * @param bad   Problem condition
	 * @param warn  Worth-a-look condition
	 * @param ok    Level otherwise, Good by default
	 * @return The level
	 */
	public static Level Of(bool bad, bool warn, Level ok = Level.Good) => bad ? Level.Bad : warn ? Level.Warn : ok;
}

/**
 * @brief Colored text, any ContentControl inside a ToolView shows it through the ToolTemplates data templates
 * @param Text   Text
 * @param Level  Color
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_tools
 */
public sealed record Leveled(string Text, Level Level = Level.None) {
	public bool Muted => Level == Level.Muted;
	public bool Good => Level == Level.Good;
	public bool Warn => Level == Level.Warn;
	public bool Bad => Level == Level.Bad;
	public bool Info => Level == Level.Info;
	public bool Accent => Level == Level.Accent;
}

/**
 * @brief A muted label and its value, put a list of these in a Rows control and the labels line up
 * @param Label  Left column text
 * @param Value  Right column text
 * @param Level  Color of the value
 * @param Tip    Optional tooltip
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_tools
 */
public sealed record Row(string Label, string Value, Level Level = Level.None, string? Tip = null) {
	public bool Good => Level == Level.Good;
	public bool Warn => Level == Level.Warn;
	public bool Bad => Level == Level.Bad;
	public bool Info => Level == Level.Info;
	public bool Accent => Level == Level.Accent;
}

/**
 * @brief A filled bar with its label on top, stretched over the width its row leaves
 * @param Fraction  Fill, 0..1
 * @param Label     Text over the bar, usually the percentage
 * @param Level     Bar color
 * @param Tip       Optional tooltip
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_tools
 */
public sealed record Share(double Fraction, string Label, Level Level = Level.None, string? Tip = null) {
	public bool Good => Level == Level.Good;
	public bool Warn => Level == Level.Warn;
	public bool Bad => Level == Level.Bad;
	public bool Info => Level == Level.Info;
	public bool Accent => Level == Level.Accent;

	/**
	 * @brief Makes a bar labeled with its rounded percentage; `fraction` is clamped to 0..1, so 0.374 gives a bar labeled `37%`
	 */
	public static Share Of(double fraction) {
		var clamped = Math.Clamp(fraction, 0.0, 1.0);
		return new Share(clamped, $"{(clamped * 100.0).ToString("0", CultureInfo.InvariantCulture)}%");
	}
}

/**
 * @brief A heading, one colored word and a detail line, such as "Broadphase / OK / 0.4 ms of 16"
 * @param Heading  Left column
 * @param Word     Short colored verdict
 * @param Level    Color of Word
 * @param Detail   Explanation after the word
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_tools
 */
public sealed record Verdict(string Heading, string Word, Level Level, string Detail) {
	public bool Good => Level == Level.Good;
	public bool Warn => Level == Level.Warn;
	public bool Bad => Level == Level.Bad;
	public bool Info => Level == Level.Info;
	public bool Accent => Level == Level.Accent;
}

/**
 * @brief One slice of a StackedBar
 * @param Label  Name shown in the hover tooltip
 * @param Value  Size of the slice, in the bar's unit
 * @param Index  Palette index for the color, wrapping around
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_tools
 */
public sealed record Segment(string Label, double Value, int Index);

/**
 * @brief A number in a fixed-width cell between muted words, so a changing number never shifts the text after it
 * @param Prefix  Muted text before, or null
 * @param Value   The number as text
 * @param Suffix  Muted text after, or null
 * @param Level   Color of the number
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_tools
 */
public sealed record Stat(string? Prefix, string Value, string? Suffix = null, Level Level = Level.None) {
	public bool Good => Level == Level.Good;
	public bool Warn => Level == Level.Warn;
	public bool Bad => Level == Level.Bad;
	public bool Info => Level == Level.Info;
	public bool Accent => Level == Level.Accent;
}
