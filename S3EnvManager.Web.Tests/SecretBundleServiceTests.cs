using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using S3EnvManager.Database;
using S3EnvManager.Database.Models;
using S3EnvManager.Sops;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

public class SecretBundleServiceTests
{
	private const string PostgresConnectionString =
		"Host=localhost;Port=55432;Database=s3envmanagerdb;Username=postgres;Password=postgres";
	private const string TestBucket = "fake-bucket";

	[Fact]
	public async Task HappyPath_SaveThenReload_ReturnsSameValues()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("happy-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var session = await service.LoadForEditAsync(env.Id);
		Assert.Null(session.BaseETag);
		Assert.Empty(session.Values);

		var values = new Dictionary<string, string> { ["FOO"] = "bar", ["DB_PASSWORD"] = "hunter2" };
		var outcome = await service.SaveAsync(env.Id, session.Values, session.BaseETag, values);
		var success = Assert.IsType<SaveSuccess>(outcome);
		Assert.NotNull(success.NewETag);

		var reloaded = await service.LoadForEditAsync(env.Id);
		Assert.Equal(values, reloaded.Values);
		Assert.Equal(success.NewETag, reloaded.BaseETag);
	}

	// 값마다 개별 암호화해 한 줄 ciphertext로 직렬화하므로 개행이 있는 값도 안전하게 왕복돼야 한다.
	[Fact]
	public async Task HappyPath_SaveThenReload_PreservesMultilineValue()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("multiline-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var pemLikeValue = "-----BEGIN CERTIFICATE-----\n" +
			"MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA...\n" +
			"-----END CERTIFICATE-----\n";
		var values = new Dictionary<string, string> { ["CERT_PEM"] = pemLikeValue, ["SHORT"] = "ok" };

		var session = await service.LoadForEditAsync(env.Id);
		var outcome = await service.SaveAsync(env.Id, session.Values, session.BaseETag, values);
		Assert.IsType<SaveSuccess>(outcome);

		var reloaded = await service.LoadForEditAsync(env.Id);
		Assert.Equal(pemLikeValue, reloaded.Values["CERT_PEM"]);
		Assert.Equal(values, reloaded.Values);
	}

	[Theory]
	[InlineData("FOO=BAR")]
	[InlineData("FOO\nsops_mac=tampered")]
	[InlineData("sops_mac")]
	public async Task SaveAsync_RejectsKeysThatWouldBreakSopsFormat_AndDoesNotTouchPrimaryStorage(
		string invalidKey)
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("badkey-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var values = new Dictionary<string, string> { [invalidKey] = "whatever" };
		var outcome = await service.SaveAsync(env.Id, new Dictionary<string, string>(), null, values);
		Assert.IsType<SaveFailed>(outcome);

		var session = await service.LoadForEditAsync(env.Id);
		Assert.Null(session.BaseETag);
		Assert.Empty(session.Values);
	}

	[Fact]
	public async Task Conflict_NonOverlappingKeys_AutoMergesWithoutRealConflict()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("merge-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var baseValues = new Dictionary<string, string> { ["A"] = "1", ["B"] = "1" };
		var initial = await service.SaveAsync(env.Id, new Dictionary<string, string>(), null, baseValues);
		Assert.IsType<SaveSuccess>(initial);

		var sessionA = await service.LoadForEditAsync(env.Id);
		var sessionB = await service.LoadForEditAsync(env.Id);

		var bValues = new Dictionary<string, string>(sessionB.Values) { ["B"] = "9" };
		var outcomeB = await service.SaveAsync(env.Id, sessionB.Values, sessionB.BaseETag, bValues);
		Assert.IsType<SaveSuccess>(outcomeB);

		var aValues = new Dictionary<string, string>(sessionA.Values) { ["A"] = "2" };
		var outcomeA = await service.SaveAsync(env.Id, sessionA.Values, sessionA.BaseETag, aValues);
		var conflict = Assert.IsType<SaveConflict>(outcomeA);
		Assert.Empty(conflict.RealConflicts);
		Assert.Contains("B", conflict.AutoAppliedTheirsKeys);
		Assert.Equal("2", conflict.MergedValues["A"]);
		Assert.Equal("9", conflict.MergedValues["B"]);

		var retryOutcome = await service.SaveAsync(
			env.Id, conflict.TheirsSnapshot, conflict.TheirsETag, conflict.MergedValues);
		var success = Assert.IsType<SaveSuccess>(retryOutcome);

		var final = await service.LoadForEditAsync(env.Id);
		Assert.Equal("2", final.Values["A"]);
		Assert.Equal("9", final.Values["B"]);
		Assert.Equal(success.NewETag, final.BaseETag);
	}

	[Fact]
	public async Task Conflict_SameKeyDifferentValues_ReturnsRealConflictForUserToResolve()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("realconflict-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var initial = await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string> { ["A"] = "1" });
		Assert.IsType<SaveSuccess>(initial);

		var sessionA = await service.LoadForEditAsync(env.Id);
		var sessionB = await service.LoadForEditAsync(env.Id);

		var outcomeB = await service.SaveAsync(env.Id, sessionB.Values, sessionB.BaseETag,
			new Dictionary<string, string>(sessionB.Values) { ["A"] = "from-b" });
		Assert.IsType<SaveSuccess>(outcomeB);

		var outcomeA = await service.SaveAsync(env.Id, sessionA.Values, sessionA.BaseETag,
			new Dictionary<string, string>(sessionA.Values) { ["A"] = "from-a" });
		var conflict = Assert.IsType<SaveConflict>(outcomeA);

		var realConflict = Assert.Single(conflict.RealConflicts);
		Assert.Equal("A", realConflict.Key);
		Assert.Equal("from-a", realConflict.Mine);
		Assert.Equal("from-b", realConflict.Theirs);
	}

	// 화면이 이 타입으로 "CMK 미등록" 안내와 다른 저장 오류를 구분한다.
	[Fact]
	public void ActiveCmkMissingException_CarriesRole()
	{
		var exception = new ActiveCmkMissingException(CmkRole.App);
		Assert.Equal(CmkRole.App, exception.Role);
		Assert.StartsWith("App role", exception.Message);
	}

	[Fact]
	public async Task ListHistoryAsync_ReturnsEmptyList_WhenBundleNeverSaved()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (_, env) = await fixture.RegisterAppAsync("nohistory-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		Assert.Empty(await service.ListHistoryAsync(env.Id, SecretBundleKind.Base));
		Assert.Empty(await service.ListHistoryAsync(env.Id, SecretBundleKind.Overwrite));
	}

	[Fact]
	public async Task ListHistoryAsync_ReturnsNewestFirst_AndLoadVersionAsync_DecryptsEachVersion()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("history-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var valuesA = new Dictionary<string, string> { ["A"] = "1" };
		var outcomeA = await service.SaveAsync(env.Id, new Dictionary<string, string>(), null, valuesA);
		Assert.IsType<SaveSuccess>(outcomeA);

		var sessionB = await service.LoadForEditAsync(env.Id);
		var valuesB = new Dictionary<string, string> { ["A"] = "2" };
		var outcomeB = await service.SaveAsync(env.Id, sessionB.Values, sessionB.BaseETag, valuesB);
		Assert.IsType<SaveSuccess>(outcomeB);

		var history = await service.ListHistoryAsync(env.Id);
		Assert.Equal(2, history.Count);
		for (var i = 1; i < history.Count; i++)
		{
			Assert.True(history[i - 1].LastModified >= history[i].LastModified);
		}

		var latestVersion = Assert.Single(history, v => v.IsLatest);
		var oldVersion = Assert.Single(history, v => !v.IsLatest);

		Assert.Equal(valuesB, await service.LoadVersionAsync(env.Id, latestVersion.VersionId));
		Assert.Equal(valuesA, await service.LoadVersionAsync(env.Id, oldVersion.VersionId));
	}

	// 히스토리 화면은 버전마다 HEAD를 한 번 더 부르고 전 행을 한꺼번에 렌더링하므로 상한이 있다.
	// 상한을 넘겨 저장해도 최신 것만 상한만큼 돌아와야 한다(오래된 쪽이 잘린다).
	[Fact]
	public async Task ListHistoryAsync_CapsToNewestVersions_WhenHistoryGrowsBeyondLimit()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("histcap-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		const Int32 saveCount = 55;
		string? eTag = null;
		var previous = new Dictionary<string, string>();
		for (var i = 0; i < saveCount; i++)
		{
			var values = new Dictionary<string, string> { ["A"] = i.ToString() };
			var outcome = await service.SaveAsync(env.Id, previous, eTag, values);
			var success = Assert.IsType<SaveSuccess>(outcome);
			eTag = success.NewETag;
			previous = values;
		}

		var history = await service.ListHistoryAsync(env.Id);
		Assert.True(history.Count < saveCount, $"상한이 적용되지 않았습니다(전체 {saveCount}건이 그대로 반환됨).");

		// 잘린 쪽은 오래된 버전이어야 한다 - 최신 버전은 반드시 남는다.
		Assert.Contains(history, v => v.IsLatest);
		var newest = history.MaxBy(v => v.LastModified)!;
		Assert.Equal(
			new Dictionary<string, string> { ["A"] = (saveCount - 1).ToString() },
			await service.LoadVersionAsync(env.Id, newest.VersionId));
	}

	// ListVersions 응답에는 커스텀 메타데이터가 없어 actorEmail은 버전별 조회로 다시 읽어와야
	// 한다 - 그 왕복이 맞물리는지 확인한다.
	[Fact]
	public async Task ListHistoryAsync_ReturnsActorEmail_ForEachSavedVersion()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("historyactor-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var outcomeA = await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string> { ["A"] = "1" },
			actorEmail: "alice@example.com");
		Assert.IsType<SaveSuccess>(outcomeA);

		var sessionB = await service.LoadForEditAsync(env.Id);
		var outcomeB = await service.SaveAsync(
			env.Id, sessionB.Values, sessionB.BaseETag, new Dictionary<string, string> { ["A"] = "2" },
			actorEmail: "bob@example.com");
		Assert.IsType<SaveSuccess>(outcomeB);

		var history = await service.ListHistoryAsync(env.Id);
		var latestVersion = Assert.Single(history, v => v.IsLatest);
		var oldVersion = Assert.Single(history, v => !v.IsLatest);

		Assert.Equal("bob@example.com", latestVersion.ActorEmail);
		Assert.Equal("alice@example.com", oldVersion.ActorEmail);
	}

	[Fact]
	public async Task ListHistoryAsync_ReturnsNullActorEmail_WhenSavedWithoutActorEmail()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync(
			"historynoactor-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var outcome = await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string> { ["A"] = "1" });
		Assert.IsType<SaveSuccess>(outcome);

		var history = await service.ListHistoryAsync(env.Id);
		var version = Assert.Single(history);
		Assert.Null(version.ActorEmail);
	}

	[Fact]
	public async Task VerificationFailure_RollsBackToPreviousVersion_AndDoesNotAdvanceETag()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("rollback-" + Guid.NewGuid().ToString("N")[..8]);
		var normalService = fixture.CreateService();

		var initialValues = new Dictionary<string, string> { ["A"] = "1" };
		var initial = await normalService.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, initialValues);
		var initialSuccess = Assert.IsType<SaveSuccess>(initial);

		var session = await normalService.LoadForEditAsync(env.Id);
		Assert.Equal(initialValues, session.Values);

		// put 이후 두 번째 GetCurrentAsync 호출(검증 단계)에서만 내용을 깨뜨린다.
		var corruptingService = fixture.CreateService(
			store => new CorruptingSecretObjectStore(store, corruptOnCallNumber: 2));
		var badOutcome = await corruptingService.SaveAsync(env.Id, session.Values, session.BaseETag,
			new Dictionary<string, string> { ["A"] = "2" });
		Assert.IsType<SaveFailed>(badOutcome);

		var afterRollback = await normalService.LoadForEditAsync(env.Id);
		Assert.Equal(initialValues, afterRollback.Values);
		Assert.Equal(initialSuccess.NewETag, afterRollback.BaseETag);
	}

	// 저장 직후 자체 검증이 KMS를 다시 부르지 않고 로컬 데이터 키로만 값/MAC을 확인하므로, 값은
	// 멀쩡한데 트레일러(admin ARN)만 깨진 경우를 값 비교만으로는 못 잡을 위험이 있다 - 검증이 트레일러
	// 구조까지 함께 확인해 여전히 실패로 처리하고 롤백하는지 확인한다.
	[Fact]
	public async Task VerificationFailure_WhenTrailerTampered_RollsBackEvenThoughValuesMatch()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("trailer-" + Guid.NewGuid().ToString("N")[..8]);
		var normalService = fixture.CreateService();

		var initialValues = new Dictionary<string, string> { ["A"] = "1" };
		var initial = await normalService.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, initialValues);
		var initialSuccess = Assert.IsType<SaveSuccess>(initial);

		var session = await normalService.LoadForEditAsync(env.Id);
		Assert.Equal(initialValues, session.Values);

		// put 이후 두 번째 GetCurrentAsync 호출(검증 단계)에서만 트레일러의 admin ARN을 바꿔치기한다.
		var tamperingService = fixture.CreateService(
			store => new TrailerTamperingSecretObjectStore(store, tamperOnCallNumber: 2));
		var badOutcome = await tamperingService.SaveAsync(env.Id, session.Values, session.BaseETag,
			new Dictionary<string, string> { ["A"] = "2" });
		Assert.IsType<SaveFailed>(badOutcome);

		var afterRollback = await normalService.LoadForEditAsync(env.Id);
		Assert.Equal(initialValues, afterRollback.Values);
		Assert.Equal(initialSuccess.NewETag, afterRollback.BaseETag);
	}

	[Fact]
	public async Task SetExpiration_SaveThenReload_PersistsExpiration_AndAuditsChange()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("expiration-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var expiresAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
		var values = new Dictionary<string, string> { ["FOO"] = "bar", ["BAR"] = "baz" };
		var expirations = new Dictionary<string, DateTimeOffset?> { ["FOO"] = expiresAt };
		var outcome = await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, values, actorUserId: "user-1",
			editedExpirations: expirations);
		Assert.IsType<SaveSuccess>(outcome);

		var reloaded = await service.LoadForEditAsync(env.Id);
		Assert.True(reloaded.Expirations.TryGetValue("FOO", out var actualExpiresAt));
		Assert.Equal(expiresAt, actualExpiresAt);
		Assert.False(reloaded.Expirations.ContainsKey("BAR"));

		await using var db = Fixture.CreateDbContextForAssertions();
		var log = await db.AuditLogs.AsNoTracking()
			.Where(a => a.AppId == app.Id && a.EventType == AuditEventTypes.SecretEdited)
			.OrderByDescending(a => a.OccurredAt)
			.FirstAsync();
		Assert.Contains("expirationsChanged", log.Details);
		Assert.Contains("FOO", log.Details);
	}

	[Fact]
	public async Task DeletingKey_RemovesItsExpiration()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync(
			"expiration-del-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var expiresAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
		var values = new Dictionary<string, string> { ["FOO"] = "bar" };
		var expirations = new Dictionary<string, DateTimeOffset?> { ["FOO"] = expiresAt };
		var initial = await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, values, editedExpirations: expirations);
		var initialSuccess = Assert.IsType<SaveSuccess>(initial);

		var withoutKey = new Dictionary<string, string>();
		var outcome = await service.SaveAsync(
			env.Id, values, initialSuccess.NewETag, withoutKey, editedExpirations: expirations);
		Assert.IsType<SaveSuccess>(outcome);

		var reloaded = await service.LoadForEditAsync(env.Id);
		Assert.Empty(reloaded.Expirations);
	}

	[Fact]
	public async Task SaveThenReload_PreservesComments_AndAuditsOnlyThatTheyChanged()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("comment-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var values = new Dictionary<string, string> { ["HOST"] = "picomq:9092", ["PASSWORD"] = "hunter2" };
		IReadOnlyList<SecretComment> comments =
		[
			new SecretComment("HOST", " 접속 정보"),
			new SecretComment("PASSWORD", "# SASL type: PLAIN"),
			new SecretComment(null, " 끝"),
		];
		var outcome = await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, values, editedComments: comments);
		Assert.IsType<SaveSuccess>(outcome);

		var reloaded = await service.LoadForEditAsync(env.Id);
		Assert.Equal(values, reloaded.Values);
		Assert.Equal(comments, reloaded.Comments);

		// 주석만 바꿔도 저장/감사 로그가 남되, 주석 내용 자체는 로그에 남지 않아야 한다.
		IReadOnlyList<SecretComment> edited = [new SecretComment("HOST", " 바뀐 주석")];
		var second = await service.SaveAsync(
			env.Id, reloaded.Values, reloaded.BaseETag, reloaded.Values,
			baseComments: reloaded.Comments, editedComments: edited);
		Assert.IsType<SaveSuccess>(second);
		Assert.Equal(edited, (await service.LoadForEditAsync(env.Id)).Comments);

		await using var db = Fixture.CreateDbContextForAssertions();
		var log = await db.AuditLogs.AsNoTracking()
			.Where(l => l.AppId == app.Id)
			.OrderByDescending(l => l.OccurredAt)
			.FirstAsync();
		Assert.Contains("\"commentsChanged\":true", log.Details);
		Assert.DoesNotContain("바뀐 주석", log.Details);
	}

	[Fact]
	public async Task Save_CommentWithNewline_IsRejected()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (_, env) = await fixture.RegisterAppAsync("comment-nl-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		var outcome = await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string> { ["A"] = "1" },
			editedComments: [new SecretComment(null, "x\nB=injected")]);

		Assert.IsType<SaveFailed>(outcome);
	}

	// 다른 사용자가 주석만 바꾼 사이 내가 값만 바꿔 저장하면, 재시도 결과에 상대의 주석이 남아야 한다.
	[Fact]
	public async Task Conflict_TheirsChangedComments_MergedCommentsKeepTheirs()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (_, env) = await fixture.RegisterAppAsync("comment-merge-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();

		Assert.IsType<SaveSuccess>(await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string> { ["A"] = "1" },
			editedComments: [new SecretComment("A", " v1")]));
		var sessionA = await service.LoadForEditAsync(env.Id);
		var sessionB = await service.LoadForEditAsync(env.Id);

		IReadOnlyList<SecretComment> theirsComments = [new SecretComment("A", " v2")];
		Assert.IsType<SaveSuccess>(await service.SaveAsync(
			env.Id, sessionB.Values, sessionB.BaseETag, sessionB.Values,
			baseComments: sessionB.Comments, editedComments: theirsComments));

		var conflict = Assert.IsType<SaveConflict>(await service.SaveAsync(
			env.Id, sessionA.Values, sessionA.BaseETag, new Dictionary<string, string> { ["A"] = "2" },
			baseComments: sessionA.Comments, editedComments: sessionA.Comments));
		Assert.Equal(theirsComments, conflict.MergedComments);

		Assert.IsType<SaveSuccess>(await service.SaveAsync(
			env.Id, conflict.TheirsSnapshot, conflict.TheirsETag, conflict.MergedValues,
			baseComments: conflict.TheirsComments, editedComments: conflict.MergedComments));
		var final = await service.LoadForEditAsync(env.Id);
		Assert.Equal("2", final.Values["A"]);
		Assert.Equal(theirsComments, final.Comments);
	}

	private static Task<bool> IsEnvironmentAvailableAsync() => TestEnvironment.IsPostgresAvailableAsync();

	// 충돌 병합으로 끼어든 상대방의 키는 내 화면에 없었으므로 만료일 맵에도 없다 - 지우면 안 된다.
	[Fact]
	public async Task Save_KeepsExpiration_OfKeyNotMentionedInExpirationMap()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (_, env) = await fixture.RegisterAppAsync("exp-merge-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();
		var expiresAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
		var theirs = new Dictionary<string, string> { ["MINE"] = "1", ["THEIRS"] = "2" };
		var first = Assert.IsType<SaveSuccess>(await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, theirs,
			editedExpirations: new Dictionary<string, DateTimeOffset?>
				{ ["MINE"] = expiresAt, ["THEIRS"] = expiresAt }));

		Assert.IsType<SaveSuccess>(await service.SaveAsync(
			env.Id, theirs, first.NewETag, theirs,
			editedExpirations: new Dictionary<string, DateTimeOffset?> { ["MINE"] = null }));

		var expiration = Assert.Single((await service.LoadForEditAsync(env.Id)).Expirations);
		Assert.Equal("THEIRS", expiration.Key);
	}

	// PUT 성공 후 커밋 실패나 외부 편집으로 DB의 ETag 기록이 S3와 어긋나도 저장할 수 있어야 한다.
	[Fact]
	public async Task Save_Succeeds_WhenDatabaseETagIsStaleButBaseMatchesS3()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (_, env) = await fixture.RegisterAppAsync("etag-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();
		var values = new Dictionary<string, string> { ["FOO"] = "1" };
		Assert.IsType<SaveSuccess>(
			await service.SaveAsync(env.Id, new Dictionary<string, string>(), null, values));
		await using (var db = Fixture.CreateDbContextForAssertions())
		{
			(await db.Envs.SingleAsync(e => e.Id == env.Id)).LastKnownETag = "stale";
			await db.SaveChangesAsync();
		}

		var session = await service.LoadForEditAsync(env.Id);
		var saved = Assert.IsType<SaveSuccess>(await service.SaveAsync(
			env.Id, session.Values, session.BaseETag, new Dictionary<string, string> { ["FOO"] = "2" }));

		await using var assertDb = Fixture.CreateDbContextForAssertions();
		Assert.Equal(saved.NewETag, (await assertDb.Envs.SingleAsync(e => e.Id == env.Id)).LastKnownETag);
	}

	// 행 잠금은 S3를 직접 고치는 쓰기를 막지 못한다 - 읽기와 쓰기 사이의 변경은 조건부 쓰기가 잡는다.
	[Fact]
	public async Task Save_ReturnsConflict_WhenObjectChangesBetweenReadAndWrite()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (_, env) = await fixture.RegisterAppAsync("etag-race-" + Guid.NewGuid().ToString("N")[..8]);
		var service = fixture.CreateService();
		var values = new Dictionary<string, string> { ["FOO"] = "1" };
		var first = Assert.IsType<SaveSuccess>(
			await service.SaveAsync(env.Id, new Dictionary<string, string>(), null, values));

		var racing = fixture.CreateService(inner => new RacingSecretObjectStore(inner));
		var conflict = Assert.IsType<SaveConflict>(await racing.SaveAsync(
			env.Id, values, first.NewETag, new Dictionary<string, string> { ["FOO"] = "2" }));

		var session = await service.LoadForEditAsync(env.Id);
		Assert.Equal("1", session.Values["FOO"]);
		Assert.Equal(session.BaseETag, conflict.TheirsETag);
	}

	// PUT 직후 커밋 전에 일시 오류가 나면 delegate가 다시 돈다 - 자기가 쓴 내용을 충돌로 보면 안 된다.
	[Fact]
	public async Task Save_Succeeds_WhenTransientFailureAfterPutTriggersRetry()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (_, env) = await fixture.RegisterAppAsync("etag-retry-" + Guid.NewGuid().ToString("N")[..8]);
		var failure = new FailFirstEnvUpdateInterceptor();
		await using var db = new ApplicationDbContext(
			new DbContextOptionsBuilder<ApplicationDbContext>()
				.UseNpgsql(PostgresConnectionString, o => o.EnableRetryOnFailure())
				.AddInterceptors(failure).Options);
		var service = new SecretBundleService(
			db, fixture.Store, fixture.Kms, fixture.Kms, new AuditLogger(db, TimeProvider.System),
			new PrimaryStorageSettingsStore(db, TimeProvider.System), TimeProvider.System);

		Assert.IsType<SaveSuccess>(await service.SaveAsync(
			env.Id, new Dictionary<string, string>(), null,
			new Dictionary<string, string> { ["FOO"] = "1" }));

		Assert.True(failure.Failed);
		Assert.Equal("1", (await service.LoadForEditAsync(env.Id)).Values["FOO"]);
	}

	private sealed class FailFirstEnvUpdateInterceptor : SaveChangesInterceptor
	{
		public bool Failed { get; private set; }

		public override ValueTask<InterceptionResult<Int32>> SavingChangesAsync(
			DbContextEventData eventData, InterceptionResult<Int32> result,
			CancellationToken cancellationToken = default)
		{
			if (!Failed && eventData.Context!.ChangeTracker.Entries<Env>().Any())
			{
				Failed = true;
				throw new TimeoutException("일시 오류 흉내");
			}
			return ValueTask.FromResult(result);
		}
	}

	private sealed class Fixture
	{
		public FakeKmsKeyOperations Kms { get; } = new();
		public FakeSecretObjectStore Store { get; } = new();

		public static async Task<Fixture> CreateAsync()
		{
			var fixture = new Fixture();
			await using var db = CreateDbContext();
			await GetOrCreateActiveCmkAsync(db, CmkRole.Admin);
			await GetOrCreateActiveCmkAsync(db, CmkRole.App);
			await new PrimaryStorageSettingsStore(db, TimeProvider.System).SaveAsync(null, TestBucket);
			return fixture;
		}

		public async Task<(App App, Env Env)> RegisterAppAsync(string appName)
		{
			await using var db = CreateDbContext();
			var app = new App
			{
				Id = Guid.NewGuid(), Name = appName, CreatedAt = DateTimeOffset.UtcNow
			};
			var env = new Env { Id = Guid.NewGuid(), AppId = app.Id, Name = EnvName.Dev };
			app.Envs.Add(env);
			db.Apps.Add(app);
			await db.SaveChangesAsync();
			return (app, env);
		}

		public SecretBundleService CreateService(
			Func<ISecretObjectStore, ISecretObjectStore>? wrapStore = null)
		{
			var db = CreateDbContext();
			ISecretObjectStore store = Store;
			if (wrapStore is not null)
			{
				store = wrapStore(store);
			}
			return new SecretBundleService(
				db, store, Kms, Kms, new AuditLogger(db, TimeProvider.System),
				new PrimaryStorageSettingsStore(db, TimeProvider.System), TimeProvider.System);
		}

		private static async Task<string> GetOrCreateActiveCmkAsync(ApplicationDbContext db, CmkRole role)
		{
			var existing = await db.CmkRegistrations.AsNoTracking()
				.Where(c => c.Role == role && c.Status == CmkStatus.Active)
				.Select(c => c.Arn)
				.FirstOrDefaultAsync();
			if (existing is not null)
			{
				return existing;
			}

			var arn = $"arn:aws:kms:ap-northeast-2:000000000000:key/fake-{Guid.NewGuid():N}";
			db.CmkRegistrations.Add(new CmkRegistration
			{
				CmkId = Guid.NewGuid(),
				Arn = arn,
				Role = role,
				Status = CmkStatus.Active,
				CreatedAt = DateTimeOffset.UtcNow,
			});
			await db.SaveChangesAsync();
			return arn;
		}

		public static ApplicationDbContext CreateDbContextForAssertions() => CreateDbContext();

		private static ApplicationDbContext CreateDbContext() =>
			new(
				new DbContextOptionsBuilder<ApplicationDbContext>()
					.UseNpgsql(PostgresConnectionString).Options);
	}
}
