using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class OpeningBookTests
{
    [Test]
    public async Task VerifyBooksChecksOptionalManifestBeforeRegeneratingTheSubset()
    {
        using var services = new ServiceCollection().AddRunnerServices().BuildServiceProvider();
        var preset = new Preset("subset"u8, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0));
        var book = await services
            .GetRequiredService<OpeningBookGenerator>()
            .GenerateAsync(preset, StrategyId.P01, 1);
        var cli = ActivatorUtilities.CreateInstance<RunnerCommands>(services);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            const string name = "subset.book.json";
            string bookPath = Path.Combine(directory.FullName, name);
            string manifestPath = Path.Combine(directory.FullName, "manifest.json");
            book.Save(bookPath);
            byte[] content = File.ReadAllBytes(bookPath);
            var entry = new
            {
                File = name,
                Entries = book.EntryCount,
                Bytes = content.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(content)),
            };
            string manifest = JsonSerializer.Serialize(
                new
                {
                    Depth = book.Depth,
                    TotalEntries = book.EntryCount,
                    TotalBytes = content.Length,
                    Files = new[] { entry },
                }
            );
            await Assert.That(await cli.VerifyBooks(directory.FullName, 0)).IsEqualTo(0);
            File.WriteAllText(manifestPath, manifest);
            await Assert.That(await cli.VerifyBooks(directory.FullName, 0)).IsEqualTo(0);
            Action<JsonNode>[] corrupt =
            [
                root =>
                    root["Files"]!
                        .AsArray()
                        .Add(
                            new JsonObject
                            {
                                ["File"] = "missing.book.json",
                                ["Entries"] = 1,
                                ["Bytes"] = 10,
                                ["Sha256"] = entry.Sha256,
                            }
                        ),
                root => root["Files"]![0]!["File"] = "other.book.json",
                root => root["Files"]![0]!["Entries"] = 0,
                root => root["Files"]![0]!["Entries"] = "1",
                root => root["Files"]![0]!["Bytes"] = 0,
                root => root["Files"]![0]!["Sha256"] = Encoding.UTF8.GetString(book.Hash),
                root => root["Files"]![0] = null,
                root => root["Depth"] = 0,
                root => root["TotalEntries"] = 0,
                root => root["TotalBytes"] = 0,
            ];
            foreach (var change in corrupt)
            {
                var root = JsonNode.Parse(manifest)!;
                change(root);
                File.WriteAllText(manifestPath, root.ToJsonString());
                await Assert
                    .That(async () => await cli.VerifyBooks(directory.FullName, 0))
                    .Throws<InvalidDataException>();
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task BookEntryCapIsOptionalAndUnlimitedByDefault()
    {
        using var services = new ServiceCollection().AddRunnerServices().BuildServiceProvider();
        var preset = new Preset("book-unlimited"u8, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0));
        var generator = services.GetRequiredService<OpeningBookGenerator>();
        var defaultBook = await generator.GenerateAsync(preset, StrategyId.P01, depth: 2);
        foreach (int invalid in new[] { -1, 0 })
            await Assert
                .That(async () =>
                    await generator.GenerateAsync(preset, StrategyId.P01, maxEntries: invalid)
                )
                .Throws<ArgumentOutOfRangeException>();
        var explicitBook = await generator.GenerateAsync(
            preset,
            StrategyId.P01,
            depth: 2,
            maxEntries: int.MaxValue
        );
        Check(
            defaultBook.Hash.SequenceEqual(explicitBook.Hash),
            "Default book generation changed."
        );
    }

    [Test]
    [Arguments(StrategyId.C06)]
    [Arguments(StrategyId.P01)]
    [Arguments(StrategyId.L08)]
    [Arguments(StrategyId.G10)]
    public async Task NonterminalHitBranchesRecoverBeforeCountingTheNextSearch(StrategyId strategy)
    {
        using var services = new ServiceCollection().AddRunnerServices().BuildServiceProvider();
        var preset = new Preset("book-hit-branches"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
        var book = await services
            .GetRequiredService<OpeningBookGenerator>()
            .GenerateAsync(preset, strategy, depth: 2);
        var factory = services.GetRequiredService<PolicyEvaluatorFactory>();
        await using var plainScope = factory.Create(new() { Workers = 1 });
        await using var bookScope = factory.Create(new() { Workers = 1 }, openingBooks: new(book));
        var plain = plainScope.ForPreset(preset);
        var cached = bookScope.ForPreset(preset);
        var initial = new PublicState(preset);
        Check(book.TryGet(initial, out var root), "Book misses its root.");
        await Compare(initial);
        var miss = initial.Observe(root.Cell, null);
        Check(book.TryGet(miss, out var second), "A positive miss branch is missing.");
        await Compare(miss);
        var outside = miss.Observe(second.Cell, null);
        Check(!book.TryGet(outside, out _), "Book exceeded its search depth.");
        await Compare(outside);
        int branches = 0;
        for (int row = 0; row < Cells.Rows; row++)
        for (int column = 0; column < Cells.Columns; column++)
            foreach (bool vertical in new[] { false, true })
            {
                if (vertical ? row + 1 >= Cells.Rows : column + 1 >= Cells.Columns)
                    continue;
                var placement = new Placement(
                    0,
                    Cells.Rectangle(row, column, vertical ? 2 : 1, vertical ? 1 : 2)
                );
                if ((placement.Mask & Cells.Bit(root.Cell)) == 0)
                    continue;
                var hit = initial.Observe(root.Cell, placement);
                Check(!book.TryGet(hit, out _), "Recovery must use the ordinary policy path.");
                Check(
                    book.TryGet(hit.RecoverAll(), out _),
                    "A positive nonterminal hit branch is missing."
                );
                await Compare(hit);
                await Compare(hit.RecoverAll());
                branches++;
            }
        Check(branches > 1, "The test must cover multiple possible public hit observations.");
        Check(
            bookScope.BookHits == branches + 2 && bookScope.BookMisses == 1,
            "Search must use the book within depth and native evaluation beyond it; recovery bypasses lookup."
        );

        async Task Compare(PublicState state)
        {
            var plan = Policy.Prepare(state, PolicyMemory.Create(strategy, state.Generation));
            var expected = await plain.EvaluateAsync(plan);
            var actual = await cached.EvaluateAsync(plan);
            Check(
                expected.Cell == actual.Cell && expected.G == actual.G,
                "Book changed a decision or its eligible set across an observation branch."
            );
        }
    }

    [Test]
    public async Task NativeBooksAreDeterministicAndPreserveEverySmallWorldTrace()
    {
        using var services = new ServiceCollection().AddRunnerServices().BuildServiceProvider();
        var generator = services.GetRequiredService<OpeningBookGenerator>();
        var factory = services.GetRequiredService<PolicyEvaluatorFactory>();
        var preset = new Preset("book-備品"u8, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        foreach (
            var strategy in new[] { StrategyId.P01, StrategyId.C06, StrategyId.L08, StrategyId.G10 }
        )
        {
            var book = await generator.GenerateAsync(preset, strategy, depth: 4);
            await generator.VerifyAsync(book);
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".book.json");
            try
            {
                File.Delete(path);
                book.Save(path);
                byte[] bytes = File.ReadAllBytes(path);
                var loaded = OpeningBook.Load(path);
                loaded.Save(path);
                Check(
                    bytes.SequenceEqual(File.ReadAllBytes(path)),
                    "Book bytes are not deterministic."
                );
                await using var plainScope = factory.Create(new() { Workers = 1, CacheBytes = 0 });
                await using var bookScope = factory.Create(
                    new() { Workers = 1, CacheBytes = 0 },
                    openingBooks: new(loaded)
                );
                var plain = plainScope.ForPreset(preset);
                var cached = bookScope.ForPreset(preset);
                for (int row = 0; row < Cells.Rows; row++)
                for (int column = 0; column < Cells.Columns; column++)
                    foreach (bool vertical in new[] { false, true })
                    {
                        if (vertical ? row + 1 >= Cells.Rows : column + 1 >= Cells.Columns)
                            continue;
                        var world = new Placement(
                            0,
                            Cells.Rectangle(row, column, vertical ? 2 : 1, vertical ? 1 : 2)
                        );
                        var state = new PublicState(preset);
                        var memory = PolicyMemory.Create(strategy);
                        while (!state.IsComplete)
                        {
                            var plan = Policy.Prepare(state, memory);
                            var expected = await plain.EvaluateAsync(plan);
                            var actual = await cached.EvaluateAsync(plan);
                            Check(
                                expected.Cell == actual.Cell && expected.G == actual.G,
                                "Book changed a decision or its eligible set."
                            );
                            var proposal = Policy.Finish(plan, actual);
                            var observation = new Observation(
                                state,
                                actual.Cell,
                                (world.Mask & Cells.Bit(actual.Cell)) != 0 ? world : null
                            );
                            memory = Policy.Apply(memory, proposal, observation);
                            state = observation.After;
                        }
                    }
                Check(
                    bookScope.BookHits > 0 && bookScope.BookMisses > 0,
                    "Both book lookup and exact fallback must be exercised."
                );
                Check(
                    bookScope.Broker.Scheduler.Snapshot.PeakWorkers <= 1,
                    "Opening books escaped the one-worker execution boundary."
                );
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    [Test]
    public async Task L08RequiresTheCurrentNumericProfileEvenWithAValidChecksum()
    {
        using var services = new ServiceCollection().AddRunnerServices().BuildServiceProvider();
        var preset = new Preset("profile"u8, new(1, 1, 1), new(1, 3, 0), new(2, 2, 0));
        var book = await services
            .GetRequiredService<OpeningBookGenerator>()
            .GenerateAsync(preset, StrategyId.L08, depth: 1);
        var document = JsonNode.Parse(book.ToUtf8())!;
        var payload = document["Payload"]!.AsObject();
        await Assert
            .That(payload["NumericProfile"]!.GetValue<string>())
            .IsEqualTo(Encoding.UTF8.GetString(ObservationBundle.NumericProfile));
        string path = Path.GetTempFileName();
        try
        {
            foreach (string? profile in new string?[] { "other-profile", null })
            {
                if (profile is null)
                    payload.Remove("NumericProfile");
                else
                    payload["NumericProfile"] = profile;
                document["Sha256"] = Convert.ToHexStringLower(
                    SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload))
                );
                File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(document));
                await Assert.That(() => OpeningBook.Load(path)).Throws<InvalidDataException>();
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task CorruptionAndIdentityMismatchesAreRejected()
    {
        using var services = new ServiceCollection().AddRunnerServices().BuildServiceProvider();
        var generator = services.GetRequiredService<OpeningBookGenerator>();
        var preset = new Preset("book-validation"u8, new(1, 1, 1), new(1, 3, 0), new(2, 2, 0));
        var book = await generator.GenerateAsync(preset, StrategyId.P01, depth: 2);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".book.json");
        try
        {
            foreach (
                string property in new[]
                {
                    "Version",
                    "Depth",
                    "Strategy",
                    "Profile",
                    "Definition",
                    "Preset",
                }
            )
            {
                File.Delete(path);
                book.Save(path);
                var node = JsonNode.Parse(File.ReadAllBytes(path))!;
                var payload = node["Payload"]!;
                payload[property] = property switch
                {
                    "Version" => JsonValue.Create(2),
                    "Depth" => JsonValue.Create(0),
                    "Strategy" => JsonValue.Create((int)StrategyId.G07),
                    _ => JsonValue.Create("mismatch"),
                };
                File.WriteAllText(path, node.ToJsonString(), new UTF8Encoding(false));
                await Assert.That(() => OpeningBook.Load(path)).Throws<InvalidDataException>();
            }
            File.Delete(path);
            book.Save(path);
            var damaged = JsonNode.Parse(File.ReadAllBytes(path))!;
            damaged["Payload"]!["Entries"]![0]!["Cell"] = 44;
            File.WriteAllText(path, damaged.ToJsonString(), new UTF8Encoding(false));
            await Assert.That(() => OpeningBook.Load(path)).Throws<InvalidDataException>();
            File.Delete(path);
            book.Save(path);
            byte[] corrupt = File.ReadAllBytes(path);
            corrupt[0] = 0xff;
            File.WriteAllBytes(path, corrupt);
            await Assert.That(() => OpeningBook.Load(path)).Throws<InvalidDataException>();
            await Assert.That(() => book.Save(path)).Throws<IOException>();
            Check(File.ReadAllBytes(path).SequenceEqual(corrupt), "Save replaced a pinned book.");
            await Assert
                .That(() => new OpeningBookCatalog(book, book))
                .Throws<InvalidDataException>();
            var changed = new Preset(preset.Id, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
            await using var scope = services
                .GetRequiredService<PolicyEvaluatorFactory>()
                .Create(openingBooks: new(book));
            await Assert.That(() => scope.ForPreset(changed)).Throws<InvalidDataException>();
            await Assert
                .That(async () => await generator.GenerateAsync(preset, StrategyId.P01, 4, 1))
                .Throws<InvalidOperationException>();
            await Assert
                .That(async () =>
                    await generator.GenerateAsync(
                        preset,
                        StrategyId.P01,
                        cancellationToken: new CancellationToken(true)
                    )
                )
                .Throws<OperationCanceledException>();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
