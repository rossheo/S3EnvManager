using Microsoft.EntityFrameworkCore;
using S3EnvManager.Database;
using S3EnvManager.Database.Models;

namespace S3EnvManager.Web.Services;

internal static class SharedSecretExpirationPromotion
{
	// 연결이 끊기는 참조가 SharedSecret의 만료일을 잃지 않도록, 그 Env에 아직 자체 만료일이 없는
	// 경우에만 KeyExpiration으로 승격 복제한다(이미 자체 만료일이 있으면 사용자 의도를 존중해
	// 덮어쓰지 않음). 저장은 호출자가 참조 행 삭제와 함께 한다.
	public static async Task PromoteAsync(
		ApplicationDbContext db, SharedSecret secret, IReadOnlyList<SharedSecretReference> references,
		TimeProvider timeProvider, CancellationToken cancellationToken)
	{
		if (secret.ExpiresAt is null)
		{
			return;
		}

		foreach (var reference in references)
		{
			var hasOwnExpiration = await db.KeyExpirations.AnyAsync(
				k => k.EnvId == reference.EnvId && k.IsOverwriteBundle == reference.IsOverwriteBundle
					&& k.KeyName == reference.KeyName,
				cancellationToken).ConfigureAwait(false);
			if (hasOwnExpiration)
			{
				continue;
			}

			db.KeyExpirations.Add(new KeyExpiration
			{
				Id = Guid.NewGuid(),
				EnvId = reference.EnvId,
				IsOverwriteBundle = reference.IsOverwriteBundle,
				KeyName = reference.KeyName,
				ExpiresAt = secret.ExpiresAt.Value,
				UpdatedAt = timeProvider.GetUtcNow(),
			});
		}
	}
}
