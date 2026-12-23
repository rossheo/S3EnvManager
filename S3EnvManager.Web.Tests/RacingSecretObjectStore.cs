using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

/// <summary>첫 PutAsync 직전에 같은 값을 다른 바이트로 덮어써, 읽기와 쓰기 사이에 끼어든 외부 쓰기를
/// 재현한다.</summary>
public sealed class RacingSecretObjectStore(ISecretObjectStore inner) : ISecretObjectStore
{
	private bool _raced;

	public Task<StoredSecretObject?> GetCurrentAsync(
		string bucket, string key, CancellationToken cancellationToken = default) =>
		inner.GetCurrentAsync(bucket, key, cancellationToken);

	public async Task<PutSecretObjectResult> PutAsync(
		string bucket, string key, string content, string? expectedETag, string? actorEmail = null,
		CancellationToken cancellationToken = default)
	{
		if (!_raced)
		{
			_raced = true;
			var current = await inner.GetCurrentAsync(bucket, key, cancellationToken).ConfigureAwait(false);
			await inner.PutAsync(
				bucket, key, current!.Content + "\n", current.ETag, cancellationToken: cancellationToken)
				.ConfigureAwait(false);
		}
		return await inner.PutAsync(bucket, key, content, expectedETag, actorEmail, cancellationToken)
			.ConfigureAwait(false);
	}

	public Task RestoreVersionAsync(
		string bucket, string key, string versionId, CancellationToken cancellationToken = default) =>
		inner.RestoreVersionAsync(bucket, key, versionId, cancellationToken);

	public Task DeleteAsync(string bucket, string key, CancellationToken cancellationToken = default) =>
		inner.DeleteAsync(bucket, key, cancellationToken);

	public Task<List<SecretObjectVersion>> ListVersionsAsync(
		string bucket, string key, bool includeActorEmail = false, Int32? maxVersions = null,
		CancellationToken cancellationToken = default) =>
		inner.ListVersionsAsync(bucket, key, includeActorEmail, maxVersions, cancellationToken);

	public Task<string> GetVersionContentAsync(
		string bucket, string key, string versionId, CancellationToken cancellationToken = default) =>
		inner.GetVersionContentAsync(bucket, key, versionId, cancellationToken);

	public Task DeleteVersionAsync(
		string bucket, string key, string versionId, CancellationToken cancellationToken = default) =>
		inner.DeleteVersionAsync(bucket, key, versionId, cancellationToken);
}
