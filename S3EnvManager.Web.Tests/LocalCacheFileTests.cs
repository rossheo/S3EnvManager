using S3EnvManager.Configuration;

namespace S3EnvManager.Web.Tests;

public sealed class LocalCacheFileTests : IDisposable
{
	private readonly string _directory = Directory.CreateTempSubdirectory("s3envmanager-tests-").FullName;

	private string CachePath => Path.Combine(_directory, "app_dev.enc");

	[Fact]
	public async Task WriteAsync_ReplacesContent_AndLeavesNoTemporaryFile()
	{
		await LocalCacheFile.WriteAsync(CachePath, "a much longer first version", CancellationToken.None);
		await LocalCacheFile.WriteAsync(CachePath, "second", CancellationToken.None);

		Assert.Equal("second", await File.ReadAllTextAsync(CachePath));
		Assert.Equal([CachePath], Directory.GetFiles(_directory));
	}

	[Fact]
	public async Task WriteAsync_KeepsPreviousCache_WhenWriteFails()
	{
		await LocalCacheFile.WriteAsync(CachePath, "good", CancellationToken.None);

		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => LocalCacheFile.WriteAsync(CachePath, "partial", new CancellationToken(canceled: true)));

		Assert.Equal("good", await File.ReadAllTextAsync(CachePath));
		Assert.Equal([CachePath], Directory.GetFiles(_directory));
	}

	public void Dispose() => Directory.Delete(_directory, recursive: true);
}
