using SchaleImRunner.Storage;

namespace SchaleImRunner.Tests;

public class ReportPublisherTests
{
    [Test]
    public async Task PooledReadbackHandlesChunkTailsAndRejectsMismatchesBeforeReuse()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "report-pool-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            foreach (int length in new[] { 1024, 1025, 4096, 4097, 8193 })
            {
                var bytes = new byte[length];
                for (int i = 0; i < bytes.Length; i++)
                    bytes[i] = (byte)(i & 255);
                string path = Path.Combine(directory, length + ".bin");
                ReportPublisher.Publish(path, bytes);
                bytes[^1] ^= 1;
                await Assert
                    .That(() => ReportPublisher.Publish(path, bytes))
                    .Throws<InvalidDataException>();
                bytes[^1] ^= 1;
                ReportPublisher.Publish(path, bytes);
                await Assert.That(File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)).IsTrue();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task EveryFaultBoundaryAllowsSafeResumeAndRejectsDifferentExistingBytes()
    {
        foreach (var stage in Enum.GetValues<ReportPublishStage>())
        {
            string directory = Path.Combine(
                Path.GetTempPath(),
                "report-test-" + Guid.NewGuid().ToString("N")
            );
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "report.json");
            try
            {
                await Assert
                    .That(() =>
                        ReportPublisher.Publish(
                            path,
                            "{\"ok\":true}"u8,
                            reached =>
                            {
                                if (reached == stage)
                                    throw new IOException("Injected publication fault.");
                            }
                        )
                    )
                    .Throws<IOException>();
                await Assert
                    .That(File.Exists(path))
                    .IsEqualTo(stage == ReportPublishStage.AfterRename);
                ReportPublisher.Publish(path, "{\"ok\":true}"u8);
                ReportPublisher.Publish(path, "{\"ok\":true}"u8);
                await Assert
                    .That(File.ReadAllBytes(path).AsSpan().SequenceEqual("{\"ok\":true}"u8))
                    .IsTrue();
                await Assert
                    .That(() => ReportPublisher.Publish(path, "{\"ok\":false}"u8))
                    .Throws<InvalidDataException>();
                await Assert.That(Directory.GetFiles(directory).Length).IsEqualTo(1);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Test]
    public async Task StreamedPublicationPreservesFaultRecoveryAndRejectsSizeAndContentChanges()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "report-stream-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            byte[] bytes = Enumerable.Range(0, 8193).Select(i => (byte)i).ToArray();
            foreach (var stage in Enum.GetValues<ReportPublishStage>())
            {
                string path = Path.Combine(directory, stage + ".bin");
                await Assert
                    .That(() =>
                        ReportPublisher.Publish(
                            path,
                            output => output.Write(bytes),
                            bytes.Length,
                            reached =>
                            {
                                if (reached == stage)
                                    throw new IOException("Injected publication fault.");
                            }
                        )
                    )
                    .Throws<IOException>();
                await Assert
                    .That(File.Exists(path))
                    .IsEqualTo(stage == ReportPublishStage.AfterRename);
                ReportPublisher.Publish(path, output => output.Write(bytes), bytes.Length);
                ReportPublisher.Publish(path, output => output.Write(bytes), bytes.Length);
                await Assert.That(File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)).IsTrue();
                bytes[^1] ^= 1;
                await Assert
                    .That(() =>
                        ReportPublisher.Publish(path, output => output.Write(bytes), bytes.Length)
                    )
                    .Throws<InvalidDataException>();
                bytes[^1] ^= 1;
                await Assert
                    .That(() =>
                        ReportPublisher.Publish(
                            path,
                            output => output.Write(bytes),
                            bytes.Length - 1
                        )
                    )
                    .Throws<InvalidDataException>();
                File.Delete(path);
                await Assert.That(Directory.GetFiles(directory).Length).IsEqualTo(0);
            }
            string empty = Path.Combine(directory, "empty.bin");
            await Assert
                .That(() => ReportPublisher.Publish(empty, _ => { }, 1))
                .Throws<InvalidDataException>();
            await Assert.That(Directory.GetFiles(directory).Length).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
