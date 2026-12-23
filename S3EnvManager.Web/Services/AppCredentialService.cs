using Microsoft.EntityFrameworkCore;
using S3EnvManager.Database;
using S3EnvManager.Database.Models;
using S3EnvManager.Sops;

namespace S3EnvManager.Web.Services;

public sealed class AppCredentialService(
	ApplicationDbContext db,
	IAppCredentialProvisioner provisioner,
	IAppSecretKeyCipher secretKeyCipher,
	IAuditLogger auditLogger,
	IPrimaryStorageSettingsStore primaryStorageSettingsStore,
	TimeProvider timeProvider) : IAppCredentialService
{
	public async Task<(AppCredential Credential, string SecretAccessKey)> IssueAsync(
		Guid appId, string? actorUserId = null, CancellationToken cancellationToken = default)
	{
		var app = await db.Apps.AsNoTracking()
			.SingleAsync(a => a.Id == appId, cancellationToken).ConfigureAwait(false);
		// 삭제가 끝난 App에 발급하면 IAM 사용자가 되살아나고, 삭제는 다시 실행되지 않아 계속 남는다.
		if (app.DeletedAt is not null)
		{
			throw new InvalidOperationException("삭제된 App에는 자격증명을 발급할 수 없습니다.");
		}
		// 활성 CMK 하나만이 아니라 등록된 app role CMK 전부를 부여한다 - 승격 이후에도
		// 재저장 전까지 옛 CMK로 감싸진 시크릿이 있을 수 있기 때문이다.
		var appCmkArns = await db.CmkRegistrations.AsNoTracking()
			.Where(c => c.Role == CmkRole.App)
			.Select(c => c.Arn)
			.ToListAsync(cancellationToken).ConfigureAwait(false);
		if (appCmkArns.Count == 0)
		{
			throw new InvalidOperationException("app role의 CMK가 등록되어 있지 않습니다. 관리자가 먼저 CMK를 등록해야 합니다.");
		}

		var bucket = await primaryStorageSettingsStore.GetLastProvisionedBucketAsync(cancellationToken)
			.ConfigureAwait(false)
			?? throw new InvalidOperationException("주 저장소가 아직 프로비저닝되지 않았습니다.");
		var provisioned = await provisioner.IssueAsync(app.Name, bucket, appCmkArns, cancellationToken)
			.ConfigureAwait(false);
		var credential = await StoreOrRevokeAsync(app, provisioned, cancellationToken).ConfigureAwait(false);

		var details = System.Text.Json.JsonSerializer.Serialize(
			new { accessKeyId = credential.AccessKeyId }, AuditJsonOptions.Default);
		await auditLogger.LogAsync(
			AuditEventTypes.CredentialIssued, actorUserId, appId, details, cancellationToken)
			.ConfigureAwait(false);

		return (credential, provisioned.SecretAccessKey);
	}

	// 저장하지 못한 키는 화면에 나타나지 않아 폐기할 방법이 없고, IAM의 사용자당 키 한도(2개)만
	// 차지한다 - 저장에 실패하면 방금 만든 키를 되돌린다.
	private async Task<AppCredential> StoreOrRevokeAsync(
		App app, ProvisionedCredential provisioned, CancellationToken cancellationToken)
	{
		AppCredential? credential = null;
		try
		{
			var (ciphertext, dataKeyId) = await secretKeyCipher.EncryptAsync(
				provisioned.SecretAccessKey, cancellationToken)
				.ConfigureAwait(false);
			credential = new AppCredential
			{
				Id = Guid.NewGuid(),
				AppId = app.Id,
				AccessKeyId = provisioned.AccessKeyId,
				EncryptedSecretKey = ciphertext,
				DataKeyId = dataKeyId,
				IssuedAt = timeProvider.GetUtcNow(),
			};
			db.AppCredentials.Add(credential);
			await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
			return credential;
		}
		catch (Exception ex)
		{
			if (credential is not null)
			{
				// 같은 회로의 다음 SaveChanges가 폐기된 키를 뒤늦게 저장하지 않게 한다.
				db.Entry(credential).State = EntityState.Detached;
			}

			try
			{
				// 요청이 취소되어 실패했더라도 정리는 끝까지 한다.
				await provisioner.RevokeAccessKeyAsync(
					app.Name, provisioned.AccessKeyId, CancellationToken.None).ConfigureAwait(false);
			}
			catch (Exception revokeException)
			{
				throw new InvalidOperationException(
					$"자격증명을 저장하지 못했고, 발급된 액세스 키 {provisioned.AccessKeyId}의 폐기에도 " +
					"실패했습니다. AWS 콘솔에서 이 키를 직접 삭제하세요.",
					new AggregateException(ex, revokeException));
			}
			throw;
		}
	}

	public Task<List<AppCredential>> ListAsync(Guid appId, CancellationToken cancellationToken = default) =>
		db.AppCredentials.AsNoTracking()
			.Where(c => c.AppId == appId)
			.OrderByDescending(c => c.IssuedAt)
			.ToListAsync(cancellationToken);

	public async Task<string> RevealAsync(
		Guid credentialId, string? actorUserId = null, CancellationToken cancellationToken = default)
	{
		var credential = await db.AppCredentials.AsNoTracking()
			.SingleAsync(c => c.Id == credentialId, cancellationToken).ConfigureAwait(false);
		var secretAccessKey = await secretKeyCipher.DecryptAsync(
			credential.EncryptedSecretKey, credential.DataKeyId, cancellationToken)
			.ConfigureAwait(false);

		// 기록에 실패하면 값도 돌려주지 않는다 - 흔적 없는 열람이 없어야 한다.
		var details = System.Text.Json.JsonSerializer.Serialize(
			new { accessKeyId = credential.AccessKeyId }, AuditJsonOptions.Default);
		await auditLogger.LogAsync(
			AuditEventTypes.CredentialRevealed, actorUserId, credential.AppId, details, cancellationToken)
			.ConfigureAwait(false);
		return secretAccessKey;
	}

	public async Task RevokeAsync(
		Guid credentialId, string? actorUserId = null, CancellationToken cancellationToken = default)
	{
		var credential = await db.AppCredentials.Include(c => c.App)
			.SingleAsync(c => c.Id == credentialId, cancellationToken).ConfigureAwait(false);
		if (credential.RevokedAt is not null)
		{
			return;
		}

		await provisioner.RevokeAccessKeyAsync(
			credential.App!.Name, credential.AccessKeyId, cancellationToken)
			.ConfigureAwait(false);
		credential.RevokedAt = timeProvider.GetUtcNow();
		await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

		var details = System.Text.Json.JsonSerializer.Serialize(
			new { accessKeyId = credential.AccessKeyId }, AuditJsonOptions.Default);
		await auditLogger.LogAsync(
			AuditEventTypes.CredentialRevoked, actorUserId, credential.AppId, details, cancellationToken)
			.ConfigureAwait(false);
	}
}