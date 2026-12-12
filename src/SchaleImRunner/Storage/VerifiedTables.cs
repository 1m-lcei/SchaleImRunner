using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using SchaleImRunner.Execution;

namespace SchaleImRunner.Storage;

internal static class VerifiedTables
{
    public static string Write(string directory, BoardStore boards, GameResult[] games)
    {
        string full = Path.GetFullPath(directory);
        if (Path.Exists(full))
            throw new IOException("Verified tables require a new output directory.");
        string temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(temporary);
        try
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var writer = Create("boards.csv.gz"))
            {
                writer.WriteLine("presetIndex,ordinal,rank,placements");
                for (int i = 0; i < boards.Count; i++)
                {
                    var board = boards.Read(i);
                    digest.AppendData(board.ContentHash);
                    writer.Write(
                        FormattableString.Invariant(
                            $"{board.PresetIndex},{board.Ordinal},{board.Rank},"
                        )
                    );
                    for (int j = 0; j < board.Placements.Length; j++)
                    {
                        var placement = board.Placements[j];
                        if (j != 0)
                            writer.Write(' ');
                        writer.Write(
                            FormattableString.Invariant($"{placement.Kind}={placement.Mask:X12}")
                        );
                    }
                    writer.WriteLine();
                }
            }
            using (var writer = Create("games.csv.gz"))
            {
                writer.WriteLine(
                    "presetIndex,ordinal,strategy,calls,misses,b2Reached,m2,w2Star,traceHash"
                );
                foreach (
                    var g in games
                        .OrderBy(g => g.Key.PresetIndex)
                        .ThenBy(g => g.Key.Ordinal)
                        .ThenBy(g => g.Key.Strategy)
                )
                {
                    writer.WriteLine(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{g.Key.PresetIndex},{g.Key.Ordinal},{g.Key.Strategy},{g.Calls},{g.Misses},{(g.B2Reached ? 1 : 0)},{g.M2},{g.W2Star},{Convert.ToHexString(g.TraceHash)}"
                        )
                    );
                }
            }
            Directory.Move(temporary, full);
            return Convert.ToHexString(digest.GetHashAndReset());
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
        }

        StreamWriter Create(string name) =>
            new(
                new GZipStream(File.Create(Path.Combine(temporary, name)), CompressionLevel.Optimal)
            )
            {
                NewLine = "\n",
            };
    }
}
