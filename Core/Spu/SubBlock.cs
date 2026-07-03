// One timed subtitle text block — the shared currency between SubtitleParser
// (which produces them from .srt text) and SubtitleImager (which renders them
// to subpicture bitmaps for SpuEncoder).
//
// NOTE: this type is declared here (rather than next to SubtitleParser.cs)
// only because the file that was expected to define it had not landed when the
// SPU port was integrated; the definition matches the usage in
// SubtitleParser.cs and Core/Text/SubtitleImager.cs exactly. Feel free to move
// it; keep the namespace and member shape.
//
// This file is part of DVDMaker, licensed under the GNU General Public License
// version 2 or later; see the LICENSE file in the repository root.

namespace DVDMaker;

/// <summary>One subtitle: display interval in seconds plus the cleaned text.</summary>
public sealed class SubBlock
{
    /// <summary>Display start, seconds from stream start (video-relative).</summary>
    public required double Start { get; set; }

    /// <summary>Display end, seconds; parser guarantees <c>End &gt; Start</c>
    /// and clamps overlaps against the next block.</summary>
    public required double End { get; set; }

    /// <summary>Cleaned subtitle text; lines separated by '\n'.</summary>
    public required string Text { get; set; }
}
