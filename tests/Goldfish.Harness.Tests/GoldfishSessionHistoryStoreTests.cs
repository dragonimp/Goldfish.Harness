using Goldfish.Harness;
using Xunit;

namespace Goldfish.Harness.Tests;

public sealed class GoldfishSessionHistoryStoreTests
{
    [Fact]
    public async Task LargeLegacyHistoryIsRejectedWithoutOverwritingIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "history-limit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "test.json");
            await using (var stream = File.Create(path)) stream.SetLength(9_890_000);
            var store = new GoldfishSessionHistoryStore(root);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AppendTurnAsync("test", "user", "assistant"));
            Assert.Equal(9_890_000, new FileInfo(path).Length);
            Assert.Single(Directory.GetFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OversizedNewTurnKeepsExistingHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "history-limit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new GoldfishSessionHistoryStore(root);
            await store.AppendTurnAsync("test", "previous user", "previous assistant");
            await Assert.ThrowsAsync<InvalidDataException>(
                () => store.AppendTurnAsync("test", "new", new string('x', 9_890_000)));
            var history = await store.LoadAsync("test");
            Assert.Equal(new[] { "previous user", "previous assistant" }, history.Select(m => m.Content));
            Assert.Single(Directory.GetFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
