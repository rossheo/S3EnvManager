namespace S3EnvManager.Configuration;

internal static class LocalCacheFile
{
	/// <summary>임시 파일에 다 쓴 뒤 바꿔치기한다 - 쓰는 도중 프로세스가 죽거나 디스크가 차도 마지막으로
	/// 성공한 캐시가 잘린 파일로 덮이지 않는다.</summary>
	public static async Task WriteAsync(string path, string content, CancellationToken cancellationToken)
	{
		// 이름 변경이 원자적이려면 같은 볼륨이어야 하므로 같은 폴더에 만든다. 같은 캐시를 쓰는 다른
		// 프로세스와 겹치지 않게 매번 다른 이름을 쓴다.
		var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
		try
		{
			await File.WriteAllTextAsync(temporaryPath, content, cancellationToken).ConfigureAwait(false);
			File.Move(temporaryPath, path, overwrite: true);
		}
		catch
		{
			File.Delete(temporaryPath);
			throw;
		}
	}
}
