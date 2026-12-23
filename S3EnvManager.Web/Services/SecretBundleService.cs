using Microsoft.EntityFrameworkCore;
using S3EnvManager.Database;
using S3EnvManager.Database.Models;
using S3EnvManager.Sops;

namespace S3EnvManager.Web.Services;

// kms는 admin role(GenerateDataKey/Encrypt/Decrypt), appKms는 app role(Encrypt만)로 동작한다 -
// 두 부트스트랩 identity 분리.
public sealed class SecretBundleService(
	ApplicationDbContext db,
	ISecretObjectStore store,
	IKmsKeyOperations kms,
	[FromKeyedServices(CmkRole.App)] IKmsKeyOperations appKms,
	IAuditLogger auditLogger,
	IPrimaryStorageSettingsStore primaryStorageSettingsStore,
	TimeProvider timeProvider,
	// 데이터 키 재사용은 opt-in이라 배선하지 않으면 꺼진 동작이 된다 - 안전한 쪽이 기본이다.
	IFeatureSwitchService? featureSwitchService = null,
	IReusableDataKeyCache? reusableDataKeyCache = null)
	: ISecretBundleService
{
	// 저장 히스토리 화면이 한 번에 가져오는 최신 버전 수 상한.
	private const Int32 HistoryPageSize = 50;

	public async Task<SecretEditSession> LoadForEditAsync(
		Guid envId, SecretBundleKind kind = SecretBundleKind.Base,
		CancellationToken cancellationToken = default)
	{
		var env = await db.Envs.Include(e => e.App).AsNoTracking()
			.SingleAsync(e => e.Id == envId, cancellationToken).ConfigureAwait(false);
		var (bucket, key) = await ObjectLocationAsync(env, kind, cancellationToken).ConfigureAwait(false);

		var expirations = await LoadExpirationsAsync(envId, kind, cancellationToken).ConfigureAwait(false);

		var stored = await store.GetCurrentAsync(bucket, key, cancellationToken).ConfigureAwait(false);
		if (stored is null)
		{
			return new SecretEditSession(
				new Dictionary<string, string>(), null, expirations, SecretComments.Empty);
		}

		var lines = await SopsEnvelopeCodec.DecryptLinesAsAdminAsync(stored.Content, kms, cancellationToken)
			.ConfigureAwait(false);
		var (values, comments) = SecretComments.Split(lines);
		return new SecretEditSession(values, stored.ETag, expirations, comments);
	}

	public async Task<SaveOutcome> SaveAsync(
		Guid envId,
		IReadOnlyDictionary<string, string> baseSnapshot,
		string? baseETag,
		IReadOnlyDictionary<string, string> editedValues,
		string? actorUserId = null,
		string? actorEmail = null,
		SecretBundleKind kind = SecretBundleKind.Base,
		IReadOnlyDictionary<string, DateTimeOffset?>? editedExpirations = null,
		IReadOnlyDictionary<string, Guid>? editedReferences = null,
		IReadOnlyList<SecretComment>? baseComments = null,
		IReadOnlyList<SecretComment>? editedComments = null,
		CancellationToken cancellationToken = default)
	{
		baseComments ??= SecretComments.Empty;
		editedComments ??= SecretComments.Empty;

		// Blazor Server는 클라이언트가 보낸 문자열을 그대로 바인딩하므로 화면 입력 제약과 무관하게
		// 서버 사이드에서 반드시 다시 검증해야 한다.
		foreach (var editedKey in editedValues.Keys)
		{
			var keyError = SecretKeyNameValidator.Validate(editedKey);
			if (keyError is not null)
			{
				return new SaveFailed($"키 이름이 올바르지 않습니다: {keyError}");
			}
		}
		var commentError = SecretComments.Validate(editedComments);
		if (commentError is not null)
		{
			return new SaveFailed(commentError);
		}

		// S3 PUT 뒤 커밋이 일시 오류로 실패하면 아래 delegate가 통째로 다시 돈다 - 그때 직전 시도에서
		// 스스로 쓴 내용을 남의 변경(충돌)으로 오인하지 않도록 재시도 단위 밖에 기억해 둔다.
		string? ownPutETag = null;

		// NpgsqlRetryingExecutionStrategy는 수동 트랜잭션을 재시도 단위 밖에서 여는 것을 허용하지
		// 않으므로 시작~커밋 전체를 delegate 안에 넣는다.
		var strategy = db.Database.CreateExecutionStrategy();
		return await strategy.ExecuteAsync(async () =>
		{
			db.ChangeTracker.Clear();
			await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken)
				.ConfigureAwait(false);

			// base ETag와 현재 S3 ETag의 비교-후-쓰기를 행 잠금으로 직렬화한다.
			var lockedEnv = await db.Envs
				.FromSqlInterpolated($"SELECT * FROM \"Envs\" WHERE \"Id\" = {envId} FOR UPDATE")
				.SingleAsync(cancellationToken).ConfigureAwait(false);
			var app = await db.Apps.AsNoTracking()
				.SingleAsync(a => a.Id == lockedEnv.AppId, cancellationToken).ConfigureAwait(false);
			// 정리(purge)까지 끝난 App에 저장하면 다시는 정리되지 않는 오브젝트가 S3에 되살아난다.
			if (app.DeletedAt is not null)
			{
				return new SaveFailed("삭제된 App에는 저장할 수 없습니다.");
			}
			var (bucket, key) = await ObjectLocationAsync(app, lockedEnv, kind, cancellationToken)
				.ConfigureAwait(false);

			// 충돌은 DB에 기록된 ETag가 아니라 S3의 실제 ETag로 판정한다 - PUT 성공 후 커밋 실패나 외부
			// 편집으로 둘이 어긋나면, DB 기준 판정은 그 번들을 영영 저장할 수 없게 만든다. 오브젝트가
			// 외부에서 삭제된 경우는 덮어쓸 상대가 없으므로 편집 중이던 전체 내용으로 다시 만든다.
			// 검증 실패 시 되돌릴 직전 버전이기도 하다.
			var previous = await store.GetCurrentAsync(bucket, key, cancellationToken).ConfigureAwait(false);
			if (previous is not null && previous.ETag != baseETag && previous.ETag != ownPutETag)
			{
				return await BuildConflictAsync(
					bucket, key, baseSnapshot, editedValues, baseComments, editedComments, cancellationToken)
					.ConfigureAwait(false);
			}

			var adminArn = await GetActiveCmkArnAsync(CmkRole.Admin, cancellationToken)
				.ConfigureAwait(false);
			var appArn = await GetActiveCmkArnAsync(CmkRole.App, cancellationToken).ConfigureAwait(false);

			// 감싼 데이터 키 재사용은 기본으로 꺼져 있다 - 데이터 키 하나가 여러 번들을 함께
			// 보호하게 되는 보안 트레이드오프가 있어 운영자가 명시적으로 켜야 한다.
			// 캐시 범위가 (App, admin ARN, app ARN)이라 CMK 승격 후 첫 저장은 자연히 새 키를 쓴다.
			SopsWrappedDataKey? reusableDataKey = null;
			var reuseEnabled = featureSwitchService is not null && reusableDataKeyCache is not null &&
				await featureSwitchService.IsEnabledAsync(
					FeatureSwitchKeys.ReuseDataKeyOnSave, cancellationToken).ConfigureAwait(false);
			if (reuseEnabled &&
				reusableDataKeyCache!.TryGet(app.Name, adminArn, appArn, out var cachedDataKey))
			{
				reusableDataKey = cachedDataKey;
			}

			var editedLines = SecretComments.Compose(editedValues, editedComments);
			var encryptResult = await SopsEnvelopeCodec.EncryptLinesAsync(
				editedLines, adminArn, appArn, app.Name, kms, appKms, reusableDataKey, cancellationToken)
				.ConfigureAwait(false);

			// 방금 만든 키만 캐시에 넣는다(재사용분을 다시 넣으면 수명이 무한정 연장된다).
			if (reuseEnabled && reusableDataKey is null)
			{
				reusableDataKeyCache!.Set(app.Name, adminArn, appArn, encryptResult.WrappedDataKey);
			}
			PutSecretObjectResult putResult;
			try
			{
				putResult = await store.PutAsync(
					bucket, key, encryptResult.Content, previous?.ETag, actorEmail, cancellationToken)
					.ConfigureAwait(false);
			}
			catch (SecretObjectChangedException)
			{
				// 행 잠금은 S3를 직접 고치는 외부 쓰기까지 막지 못한다 - 읽은 뒤 바뀌었으면 충돌이다.
				return await BuildConflictAsync(
					bucket, key, baseSnapshot, editedValues, baseComments, editedComments, cancellationToken)
					.ConfigureAwait(false);
			}
			ownPutETag = putResult.ETag;

			// 복호화 실패 등 검증 자체 예외도 값 불일치와 동일하게 취급해 롤백한다. 데이터 키는
			// 바로 위 EncryptAsync가 이미 만든 것과 같으므로 KMS를 다시 부르지 않고 로컬에서
			// 검증한다(S3 round-trip 자체는 여전히 다시 읽어서 확인한다).
			var verificationPassed = false;
			try
			{
				var verifyStored = await store.GetCurrentAsync(bucket, key, cancellationToken)
					.ConfigureAwait(false)
					?? throw new InvalidOperationException("방금 저장한 오브젝트를 다시 읽을 수 없습니다.");
				// 값뿐 아니라 주석과 줄 순서까지 그대로 읽히는지 확인한다.
				var verifiedLines = SopsEnvelopeCodec.DecryptLinesWithDataKeyAndVerifyTrailer(
					verifyStored.Content, encryptResult.DataKey, adminArn, appArn);
				verificationPassed = verifiedLines.SequenceEqual(editedLines);
			}
			catch
			{
				verificationPassed = false;
			}

			if (!verificationPassed)
			{
				await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

				if (previous is null)
				{
					await store.DeleteAsync(bucket, key, cancellationToken).ConfigureAwait(false);
					return new SaveFailed("저장 검증에 실패했습니다. 다시 시도해 주세요.");
				}

				if (previous.VersionId is not null)
				{
					await store.RestoreVersionAsync(bucket, key, previous.VersionId, cancellationToken)
						.ConfigureAwait(false);
					return new SaveFailed("저장 검증에 실패해 이전 버전으로 되돌렸습니다. 다시 시도해 주세요.");
				}

				// VersionId가 없다는 것은 버킷 버저닝이 꺼져 있다는 뜻이다(자가 치유가 정상
				// 동작했다면 있을 수 없는 상태) - 되돌릴 방법이 없으므로 오류로만 알린다.
				return new SaveFailed("저장 검증에 실패했지만 버킷 버저닝이 꺼져 있어 자동으로 되돌릴 수 없습니다. " +
					"버킷 상태를 확인하세요.");
			}

			if (kind == SecretBundleKind.Base)
			{
				lockedEnv.LastKnownETag = putResult.ETag;
			}
			else
			{
				lockedEnv.OverwriteLastKnownETag = putResult.ETag;
			}

			var changedExpirationKeys = await ApplyExpirationChangesAsync(
				envId, kind, editedValues, editedExpirations, editedReferences, cancellationToken)
				.ConfigureAwait(false);
			var changedReferenceKeys = await ApplyReferenceChangesAsync(
				envId, kind, editedValues, editedReferences, cancellationToken).ConfigureAwait(false);

			await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

			// 값 자체는 시크릿이므로 절대 로그에 남기지 않는다.
			var diff = DescribeKeyDiff(
				baseSnapshot, editedValues, changedExpirationKeys, changedReferenceKeys,
				commentsChanged: !editedComments.SequenceEqual(baseComments));
			if (diff is not null)
			{
				var eventType = kind == SecretBundleKind.Base
					? AuditEventTypes.SecretEdited
					: AuditEventTypes.OverwriteSecretEdited;
				await auditLogger.LogAsync(eventType, actorUserId, app.Id, diff, cancellationToken)
					.ConfigureAwait(false);
			}

			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

			return new SaveSuccess(putResult.ETag) as SaveOutcome;
		}).ConfigureAwait(false);
	}

	public async Task<IReadOnlyList<SecretObjectVersion>> ListHistoryAsync(
		Guid envId, SecretBundleKind kind = SecretBundleKind.Base,
		CancellationToken cancellationToken = default)
	{
		var env = await db.Envs.Include(e => e.App).AsNoTracking()
			.SingleAsync(e => e.Id == envId, cancellationToken).ConfigureAwait(false);
		var (bucket, key) = await ObjectLocationAsync(env, kind, cancellationToken).ConfigureAwait(false);

		// 화면이 전 행을 한 번에 렌더링하고 버전마다 HEAD가 붙으므로 최신 것부터 상한까지만 받는다 -
		// 되돌리기 없이 열람만 하는 화면이라 오래된 버전을 잘라도 잃는 기능이 없다.
		var versions = await store.ListVersionsAsync(
			bucket, key, includeActorEmail: true, maxVersions: HistoryPageSize,
			cancellationToken: cancellationToken)
			.ConfigureAwait(false);
		// 정리(purge)된 App의 이름을 다시 쓰면 같은 키에 옛 App의 noncurrent 버전이 남아 있을 수 있다 -
		// 이 App의 이력이 아니므로 뺀다. 경계는 이 App의 CreatedAt이 아니라 옛 App의 DeletedAt이다:
		// 삭제 후 60일간은 저장이 없어, S3와 서버의 시계가 조금 어긋나도 정상 버전을 숨기지 않는다.
		var appName = env.App!.Name;
		var previousOwnerDeletedAt = await db.Apps.AsNoTracking()
			.Where(a => a.Name == appName && a.Id != env.AppId && a.PurgedAt != null)
			.MaxAsync(a => a.DeletedAt, cancellationToken).ConfigureAwait(false);
		return versions
			.Where(v => previousOwnerDeletedAt is null || v.LastModified > previousOwnerDeletedAt)
			.OrderByDescending(v => v.LastModified)
			.ToList();
	}

	public async Task<IReadOnlyDictionary<string, string>> LoadVersionAsync(
		Guid envId, string versionId, SecretBundleKind kind = SecretBundleKind.Base,
		CancellationToken cancellationToken = default)
	{
		var env = await db.Envs.Include(e => e.App).AsNoTracking()
			.SingleAsync(e => e.Id == envId, cancellationToken).ConfigureAwait(false);
		var (bucket, key) = await ObjectLocationAsync(env, kind, cancellationToken).ConfigureAwait(false);

		var content = await store.GetVersionContentAsync(bucket, key, versionId, cancellationToken)
			.ConfigureAwait(false);
		return await SopsEnvelopeCodec.DecryptAsAdminAsync(content, kms, cancellationToken)
			.ConfigureAwait(false);
	}

	private async Task<IReadOnlyDictionary<string, DateTimeOffset>> LoadExpirationsAsync(
		Guid envId, SecretBundleKind kind, CancellationToken cancellationToken)
	{
		var isOverwriteBundle = kind == SecretBundleKind.Overwrite;
		return await db.KeyExpirations.AsNoTracking()
			.Where(k => k.EnvId == envId && k.IsOverwriteBundle == isOverwriteBundle)
			.ToDictionaryAsync(k => k.KeyName, k => k.ExpiresAt, cancellationToken)
			.ConfigureAwait(false);
	}

	// editedExpirations에 담긴 키의 만료일만 upsert/삭제한다 - 만료일을 모르는 호출자(cascade
	// 재materialize)나, 충돌 병합으로 화면에 없던 키가 끼어든 저장이 남의 만료일을 지우지 않도록
	// 언급되지 않은 키는 그대로 둔다. 예외는 둘이다: 이번에 참조로 저장하는 키는 SharedSecret이
	// 만료일을 관리하므로 자체 만료일을 지우고, editedValues에서 사라진 키의 행도 지운다.
	// 반환값은 감사 로그용으로 실제 변경(추가/변경/삭제)이 일어난 키 이름 목록이다.
	private async Task<IReadOnlyList<string>> ApplyExpirationChangesAsync(
		Guid envId,
		SecretBundleKind kind,
		IReadOnlyDictionary<string, string> editedValues,
		IReadOnlyDictionary<string, DateTimeOffset?>? editedExpirations,
		IReadOnlyDictionary<string, Guid>? editedReferences,
		CancellationToken cancellationToken)
	{
		var isOverwriteBundle = kind == SecretBundleKind.Overwrite;
		var existingByKey = await db.KeyExpirations
			.Where(k => k.EnvId == envId && k.IsOverwriteBundle == isOverwriteBundle)
			.ToDictionaryAsync(k => k.KeyName, cancellationToken).ConfigureAwait(false);

		var expirations = editedExpirations ?? new Dictionary<string, DateTimeOffset?>();
		var changedKeys = new List<string>();

		foreach (var valueKey in editedValues.Keys)
		{
			var hasExisting = existingByKey.TryGetValue(valueKey, out var existing);
			var isMentioned = expirations.TryGetValue(valueKey, out var newExpiresAt);
			if (!isMentioned && editedReferences?.ContainsKey(valueKey) != true)
			{
				continue;
			}

			if (newExpiresAt is null)
			{
				if (hasExisting)
				{
					db.KeyExpirations.Remove(existing!);
					changedKeys.Add(valueKey);
				}
				continue;
			}

			if (hasExisting)
			{
				if (existing!.ExpiresAt != newExpiresAt.Value)
				{
					existing.ExpiresAt = newExpiresAt.Value;
					existing.UpdatedAt = timeProvider.GetUtcNow();
					changedKeys.Add(valueKey);
				}
			}
			else
			{
				db.KeyExpirations.Add(new KeyExpiration
				{
					Id = Guid.NewGuid(),
					EnvId = envId,
					IsOverwriteBundle = isOverwriteBundle,
					KeyName = valueKey,
					ExpiresAt = newExpiresAt.Value,
					UpdatedAt = timeProvider.GetUtcNow(),
				});
				changedKeys.Add(valueKey);
			}
		}

		// editedValues에서 완전히 사라진(삭제된) 키의 만료일 행도 함께 정리한다.
		foreach (var (existingKey, existing) in existingByKey)
		{
			if (!editedValues.ContainsKey(existingKey))
			{
				db.KeyExpirations.Remove(existing);
				changedKeys.Add(existingKey);
			}
		}

		return changedKeys;
	}

	// editedReferences(키 -> SharedSecretId)에 담긴 키만 upsert한다 - editedReferences는 "이번
	// 저장이 아는 참조 전부"가 아니라 "이번 저장이 다루는 참조만" 담는 부분 맵으로 취급한다.
	// 그래야 cascade 재materialize(Phase 4)처럼 한 Env의 참조 중 일부(재전파 대상 SharedSecret에
	// 걸린 키)만 아는 호출자도 안전하게 SaveAsync를 쓸 수 있다 - 명시적 연결 해제는
	// ISharedSecretReferenceService.DetachAsync가 별도로 처리하므로 여기서는 "언급 안 된 키의
	// 기존 참조를 지운다"는 동작을 하지 않는다. editedValues에서 완전히 사라진(삭제된) 키의
	// 참조 행만 함께 정리한다. 반환값은 감사 로그용으로 실제 변경이 일어난 키 이름 목록이다.
	private async Task<IReadOnlyList<string>> ApplyReferenceChangesAsync(
		Guid envId,
		SecretBundleKind kind,
		IReadOnlyDictionary<string, string> editedValues,
		IReadOnlyDictionary<string, Guid>? editedReferences,
		CancellationToken cancellationToken)
	{
		var isOverwriteBundle = kind == SecretBundleKind.Overwrite;
		var existingByKey = await db.SharedSecretReferences
			.Where(r => r.EnvId == envId && r.IsOverwriteBundle == isOverwriteBundle)
			.ToDictionaryAsync(r => r.KeyName, cancellationToken).ConfigureAwait(false);

		var references = editedReferences ?? new Dictionary<string, Guid>();
		var changedKeys = new List<string>();
		var now = timeProvider.GetUtcNow();

		foreach (var valueKey in editedValues.Keys)
		{
			var hasExisting = existingByKey.TryGetValue(valueKey, out var existing);
			var hasNewReference = references.TryGetValue(valueKey, out var newSharedSecretId);

			if (!hasNewReference)
			{
				continue;
			}

			if (hasExisting)
			{
				if (existing!.SharedSecretId != newSharedSecretId)
				{
					existing.SharedSecretId = newSharedSecretId;
					existing.LastMaterializedAt = now;
					changedKeys.Add(valueKey);
				}
				else
				{
					// 같은 SharedSecret을 그대로 참조 중이어도, 이번 저장이 그 값을 반영한
					// 것이므로(예: cascade 재materialize) 동기화 시각은 갱신한다.
					existing.LastMaterializedAt = now;
				}
			}
			else
			{
				db.SharedSecretReferences.Add(new SharedSecretReference
				{
					Id = Guid.NewGuid(),
					SharedSecretId = newSharedSecretId,
					EnvId = envId,
					IsOverwriteBundle = isOverwriteBundle,
					KeyName = valueKey,
					LastMaterializedAt = now,
					CreatedAt = now,
				});
				changedKeys.Add(valueKey);
			}
		}

		// editedValues에서 완전히 사라진(삭제된) 키의 참조 행도 함께 정리한다.
		foreach (var (existingKey, existing) in existingByKey)
		{
			if (!editedValues.ContainsKey(existingKey))
			{
				db.SharedSecretReferences.Remove(existing);
				changedKeys.Add(existingKey);
			}
		}

		return changedKeys;
	}

	private async Task<SaveConflict> BuildConflictAsync(
		string bucket,
		string key,
		IReadOnlyDictionary<string, string> baseSnapshot,
		IReadOnlyDictionary<string, string> mineValues,
		IReadOnlyList<SecretComment> baseComments,
		IReadOnlyList<SecretComment> mineComments,
		CancellationToken cancellationToken)
	{
		var theirsStored = await store.GetCurrentAsync(bucket, key, cancellationToken).ConfigureAwait(false);
		var theirsLines = theirsStored is null
			? []
			: await SopsEnvelopeCodec.DecryptLinesAsAdminAsync(theirsStored.Content, kms, cancellationToken)
				.ConfigureAwait(false);
		var (theirsValues, theirsComments) = SecretComments.Split(theirsLines);

		var report = SecretMerge.Merge(baseSnapshot, mineValues, theirsValues);
		return new SaveConflict(
			report.MergedValues, report.AutoAppliedTheirsKeys, report.RealConflicts, theirsValues,
			theirsStored?.ETag,
			SecretComments.Merge(baseComments, mineComments, theirsComments), theirsComments);
	}

	private async Task<string> GetActiveCmkArnAsync(CmkRole role, CancellationToken cancellationToken)
	{
		var arn = await db.CmkRegistrations.AsNoTracking()
			.Where(c => c.Role == role && c.Status == CmkStatus.Active)
			.Select(c => c.Arn)
			.SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
		return arn ?? throw new InvalidOperationException(
			$"{role} role의 활성 CMK가 등록되어 있지 않습니다. 관리자가 먼저 CMK를 등록해야 합니다.");
	}

	private async Task<string> GetPrimaryBucketAsync(CancellationToken cancellationToken)
	{
		var bucket = await primaryStorageSettingsStore.GetLastProvisionedBucketAsync(cancellationToken)
			.ConfigureAwait(false);
		return bucket ?? throw new InvalidOperationException("주 저장소가 아직 프로비저닝되지 않았습니다.");
	}

	private async Task<(string Bucket, string Key)> ObjectLocationAsync(
		Env env, SecretBundleKind kind, CancellationToken cancellationToken)
	{
		var bucket = await GetPrimaryBucketAsync(cancellationToken).ConfigureAwait(false);
		return (bucket, SecretObjectKeys.Locate(env.App!, env, kind));
	}

	private async Task<(string Bucket, string Key)> ObjectLocationAsync(
		App app, Env env, SecretBundleKind kind, CancellationToken cancellationToken)
	{
		var bucket = await GetPrimaryBucketAsync(cancellationToken).ConfigureAwait(false);
		return (bucket, SecretObjectKeys.Locate(app, env, kind));
	}

	// 추가/변경/삭제된 키 이름과 만료일이 바뀐 키 이름만 담는다(값/만료일 자체는 절대 포함하지
	// 않음). 주석은 접속 정보 등 민감한 내용이 들어갈 수 있어 바뀌었는지 여부만 남긴다.
	// 아무것도 안 바뀌었으면 null.
	private static string? DescribeKeyDiff(
		IReadOnlyDictionary<string, string> before,
		IReadOnlyDictionary<string, string> after,
		IReadOnlyList<string> expirationsChanged,
		IReadOnlyList<string> referencesChanged,
		bool commentsChanged)
	{
		var added = after.Keys.Where(k => !before.ContainsKey(k))
			.OrderBy(k => k, StringComparer.Ordinal).ToList();
		var removed = before.Keys.Where(k => !after.ContainsKey(k))
			.OrderBy(k => k, StringComparer.Ordinal).ToList();
		var changed = after.Keys.Where(k => before.TryGetValue(k, out var v) && v != after[k])
			.OrderBy(k => k, StringComparer.Ordinal).ToList();
		var expirationsChangedSorted = expirationsChanged.Distinct()
			.OrderBy(k => k, StringComparer.Ordinal).ToList();
		var referencesChangedSorted = referencesChanged.Distinct()
			.OrderBy(k => k, StringComparer.Ordinal).ToList();

		var nothingChanged = added.Count == 0 && removed.Count == 0 && changed.Count == 0
			&& expirationsChangedSorted.Count == 0 && referencesChangedSorted.Count == 0
			&& !commentsChanged;
		if (nothingChanged)
		{
			return null;
		}

		return System.Text.Json.JsonSerializer.Serialize(
			new
			{
				added, changed, removed,
				expirationsChanged = expirationsChangedSorted,
				referencesChanged = referencesChangedSorted,
				commentsChanged,
			},
			AuditJsonOptions.Default);
	}
}
