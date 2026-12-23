using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using S3EnvManager.Database;
using S3EnvManager.Database.Models;
using S3EnvManager.Sops;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

/// <summary>공유 시크릿 참조가 실 Postgres + fake AWS(S3/KMS)로 App 경계를 지키면서 동작하는지
/// 검증한다: 그랜트 없는 App은 거부, 그랜트된 App들은 각자 자기 envelope으로 같은 평문을 받고,
/// 연결 해제는 값을 그대로 둔 채 참조만 끊는다.</summary>
public class SharedSecretReferenceServiceTests
{
	private const string PostgresConnectionString =
		"Host=localhost;Port=55432;Database=s3envmanagerdb;Username=postgres;Password=postgres";
	private const string TestBucket = "fake-bucket";

	[Fact]
	public async Task SaveWithReferencesAsync_RejectsUngrantedApp_AndSucceedsAfterGrant_WithSamePlaintext()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (appA, envA) = await fixture.RegisterAppAsync("shref-a-" + Guid.NewGuid().ToString("N")[..8]);
		var (appB, envB) = await fixture.RegisterAppAsync("shref-b-" + Guid.NewGuid().ToString("N")[..8]);

		var sharedSecretService = fixture.CreateSharedSecretService();
		var sharedSecretId = await sharedSecretService.CreateAsync(
			"ext-api-" + Guid.NewGuid().ToString("N")[..8], null, "leaked-external-api-key", null,
			actorUserId: null);

		var referenceService = fixture.CreateReferenceService();
		var editedReferences = new Dictionary<string, Guid> { ["EXTERNAL_API_KEY"] = sharedSecretId };

		// 그랜트 전이므로 거부되어야 한다.
		var rejected = await referenceService.SaveWithReferencesAsync(
			envA.Id, new Dictionary<string, string>(), null, new Dictionary<string, string>(),
			editedReferences, actorUserId: null, actorEmail: null, SecretBundleKind.Base);
		Assert.IsType<SaveFailed>(rejected);

		await sharedSecretService.GrantAsync(sharedSecretId, appA.Id, actorUserId: null);
		await sharedSecretService.GrantAsync(sharedSecretId, appB.Id, actorUserId: null);

		var outcomeA = await referenceService.SaveWithReferencesAsync(
			envA.Id, new Dictionary<string, string>(), null, new Dictionary<string, string>(),
			editedReferences, actorUserId: "user-1", actorEmail: null, SecretBundleKind.Base);
		Assert.IsType<SaveSuccess>(outcomeA);

		var outcomeB = await referenceService.SaveWithReferencesAsync(
			envB.Id, new Dictionary<string, string>(), null, new Dictionary<string, string>(),
			editedReferences, actorUserId: "user-1", actorEmail: null, SecretBundleKind.Base);
		Assert.IsType<SaveSuccess>(outcomeB);

		var bundleService = fixture.CreateBundleService();
		var sessionA = await bundleService.LoadForEditAsync(envA.Id);
		var sessionB = await bundleService.LoadForEditAsync(envB.Id);
		Assert.Equal("leaked-external-api-key", sessionA.Values["EXTERNAL_API_KEY"]);
		Assert.Equal("leaked-external-api-key", sessionB.Values["EXTERNAL_API_KEY"]);

		await using var db = Fixture.CreateDbContext();
		var reference = await db.SharedSecretReferences.AsNoTracking()
			.SingleAsync(r => r.EnvId == envA.Id && r.KeyName == "EXTERNAL_API_KEY");
		Assert.Equal(sharedSecretId, reference.SharedSecretId);
	}

	[Fact]
	public async Task SaveWithReferencesAsync_RejectsKeyNameCollisionWithOwnValue()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("shref-c-" + Guid.NewGuid().ToString("N")[..8]);

		var sharedSecretService = fixture.CreateSharedSecretService();
		var sharedSecretId = await sharedSecretService.CreateAsync(
			"ext-api-" + Guid.NewGuid().ToString("N")[..8], null, "v1", null, actorUserId: null);
		await sharedSecretService.GrantAsync(sharedSecretId, app.Id, actorUserId: null);

		var referenceService = fixture.CreateReferenceService();
		var outcome = await referenceService.SaveWithReferencesAsync(
			env.Id, new Dictionary<string, string>(), null,
			new Dictionary<string, string> { ["DUP"] = "own-value" },
			new Dictionary<string, Guid> { ["DUP"] = sharedSecretId },
			actorUserId: null, actorEmail: null, SecretBundleKind.Base);

		Assert.IsType<SaveFailed>(outcome);
	}

	[Fact]
	public async Task DetachAsync_RemovesReferenceRow_ButKeepsValueAsOwnedKey()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("shref-d-" + Guid.NewGuid().ToString("N")[..8]);

		var sharedSecretService = fixture.CreateSharedSecretService();
		var sharedSecretId = await sharedSecretService.CreateAsync(
			"ext-api-" + Guid.NewGuid().ToString("N")[..8], null, "detach-value", null, actorUserId: null);
		await sharedSecretService.GrantAsync(sharedSecretId, app.Id, actorUserId: null);

		var referenceService = fixture.CreateReferenceService();
		var editedReferences = new Dictionary<string, Guid> { ["EXTERNAL_API_KEY"] = sharedSecretId };
		var outcome = await referenceService.SaveWithReferencesAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string>(),
			editedReferences, actorUserId: null, actorEmail: null, SecretBundleKind.Base);
		Assert.IsType<SaveSuccess>(outcome);

		await referenceService.DetachAsync(
			env.Id, isOverwriteBundle: false, "EXTERNAL_API_KEY", actorUserId: null);

		await using var db = Fixture.CreateDbContext();
		Assert.False(await db.SharedSecretReferences.AsNoTracking()
			.AnyAsync(r => r.EnvId == env.Id && r.KeyName == "EXTERNAL_API_KEY"));

		var bundleService = fixture.CreateBundleService();
		var session = await bundleService.LoadForEditAsync(env.Id);
		Assert.Equal("detach-value", session.Values["EXTERNAL_API_KEY"]);
	}

	[Fact]
	public async Task UpdateAsync_CascadesNewValueToAllReferencingApps_WithoutDisturbingOwnKeys()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (appA, envA) = await fixture.RegisterAppAsync("shref-e-a-" + Guid.NewGuid().ToString("N")[..8]);
		var (appB, envB) = await fixture.RegisterAppAsync("shref-e-b-" + Guid.NewGuid().ToString("N")[..8]);

		var sharedSecretService = fixture.CreateSharedSecretService();
		var sharedSecretId = await sharedSecretService.CreateAsync(
			"ext-api-" + Guid.NewGuid().ToString("N")[..8], null, "v1", null, actorUserId: null);
		await sharedSecretService.GrantAsync(sharedSecretId, appA.Id, actorUserId: null);
		await sharedSecretService.GrantAsync(sharedSecretId, appB.Id, actorUserId: null);

		var referenceService = fixture.CreateReferenceService();
		var editedReferences = new Dictionary<string, Guid> { ["EXTERNAL_API_KEY"] = sharedSecretId };

		// App A는 자체 소유 키도 하나 가진 상태에서 참조를 추가한다 - cascade가 그 키를
		// 건드리지 않아야 한다.
		await referenceService.SaveWithReferencesAsync(
			envA.Id, new Dictionary<string, string>(), null,
			new Dictionary<string, string> { ["OWN_KEY"] = "own-value" },
			editedReferences, actorUserId: null, actorEmail: null, SecretBundleKind.Base);
		await referenceService.SaveWithReferencesAsync(
			envB.Id, new Dictionary<string, string>(), null, new Dictionary<string, string>(),
			editedReferences, actorUserId: null, actorEmail: null, SecretBundleKind.Base);

		var result = await sharedSecretService.UpdateAsync(
			sharedSecretId, description: null, newValue: "v2-rotated", expiresAt: null, actorUserId: null);
		Assert.Empty(result.Failures);

		var bundleService = fixture.CreateBundleService();
		var sessionA = await bundleService.LoadForEditAsync(envA.Id);
		var sessionB = await bundleService.LoadForEditAsync(envB.Id);
		Assert.Equal("v2-rotated", sessionA.Values["EXTERNAL_API_KEY"]);
		Assert.Equal("v2-rotated", sessionB.Values["EXTERNAL_API_KEY"]);
		Assert.Equal("own-value", sessionA.Values["OWN_KEY"]);

		await using var db = Fixture.CreateDbContext();
		var referenceA = await db.SharedSecretReferences.AsNoTracking()
			.SingleAsync(r => r.EnvId == envA.Id && r.KeyName == "EXTERNAL_API_KEY");
		var secretAfter = await db.SharedSecrets.AsNoTracking().SingleAsync(s => s.Id == sharedSecretId);
		Assert.True(referenceA.LastMaterializedAt >= secretAfter.UpdatedAt.AddSeconds(-1));
	}

	[Fact]
	public async Task ResyncAsync_IsIdempotent_AndUpdatesLastMaterializedAtWithoutChangingValue()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("shref-f-" + Guid.NewGuid().ToString("N")[..8]);

		var sharedSecretService = fixture.CreateSharedSecretService();
		var sharedSecretId = await sharedSecretService.CreateAsync(
			"ext-api-" + Guid.NewGuid().ToString("N")[..8], null, "stable-value", null, actorUserId: null);
		await sharedSecretService.GrantAsync(sharedSecretId, app.Id, actorUserId: null);

		var referenceService = fixture.CreateReferenceService();
		var editedReferences = new Dictionary<string, Guid> { ["EXTERNAL_API_KEY"] = sharedSecretId };
		await referenceService.SaveWithReferencesAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string>(),
			editedReferences, actorUserId: null, actorEmail: null, SecretBundleKind.Base);

		var result1 = await sharedSecretService.ResyncAsync(sharedSecretId, actorUserId: null);
		var result2 = await sharedSecretService.ResyncAsync(sharedSecretId, actorUserId: null);
		Assert.Empty(result1.Failures);
		Assert.Empty(result2.Failures);

		var bundleService = fixture.CreateBundleService();
		var session = await bundleService.LoadForEditAsync(env.Id);
		Assert.Equal("stable-value", session.Values["EXTERNAL_API_KEY"]);
	}

	[Fact]
	public async Task DeleteAsync_AutoDetachesReferences_AndPromotesExpirationToKeyExpiration()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("shref-g-" + Guid.NewGuid().ToString("N")[..8]);

		var sharedSecretService = fixture.CreateSharedSecretService();
		var expiresAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
		var sharedSecretId = await sharedSecretService.CreateAsync(
			"ext-api-" + Guid.NewGuid().ToString("N")[..8], null, "v1", expiresAt, actorUserId: null);
		await sharedSecretService.GrantAsync(sharedSecretId, app.Id, actorUserId: null);

		var referenceService = fixture.CreateReferenceService();
		var editedReferences = new Dictionary<string, Guid> { ["EXTERNAL_API_KEY"] = sharedSecretId };
		var outcome = await referenceService.SaveWithReferencesAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string>(),
			editedReferences, actorUserId: null, actorEmail: null, SecretBundleKind.Base);
		Assert.IsType<SaveSuccess>(outcome);

		await sharedSecretService.DeleteAsync(sharedSecretId, actorUserId: null);

		await using var db = Fixture.CreateDbContext();
		Assert.False(await db.SharedSecrets.AsNoTracking().AnyAsync(s => s.Id == sharedSecretId));
		Assert.False(await db.SharedSecretReferences.AsNoTracking()
			.AnyAsync(r => r.EnvId == env.Id && r.KeyName == "EXTERNAL_API_KEY"));

		// 값은 그대로 남아 자체 소유 키가 되고, 잃을 뻔한 만료일은 KeyExpiration으로 승격됐다.
		var bundleService = fixture.CreateBundleService();
		var session = await bundleService.LoadForEditAsync(env.Id);
		Assert.Equal("v1", session.Values["EXTERNAL_API_KEY"]);
		Assert.Equal(expiresAt, session.Expirations["EXTERNAL_API_KEY"]);
	}

	[Fact]
	public async Task ReferenceRow_CannotBeOrphaned_ForeignKeyRestrictBlocksDirectDelete()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("shref-h-" + Guid.NewGuid().ToString("N")[..8]);

		var sharedSecretService = fixture.CreateSharedSecretService();
		var sharedSecretId = await sharedSecretService.CreateAsync(
			"ext-api-" + Guid.NewGuid().ToString("N")[..8], null, "v1", null, actorUserId: null);
		await sharedSecretService.GrantAsync(sharedSecretId, app.Id, actorUserId: null);

		var referenceService = fixture.CreateReferenceService();
		var editedReferences = new Dictionary<string, Guid> { ["EXTERNAL_API_KEY"] = sharedSecretId };
		await referenceService.SaveWithReferencesAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string>(),
			editedReferences, actorUserId: null, actorEmail: null, SecretBundleKind.Base);

		// SharedSecretService.DeleteAsync를 우회해 "detach를 깜빡한 버그"를 흉내낸다 - DB가
		// 물리적으로 막아야 한다(dangling reference의 최종 안전장치).
		await using var db = Fixture.CreateDbContext();
		var secret = await db.SharedSecrets.SingleAsync(s => s.Id == sharedSecretId);
		db.SharedSecrets.Remove(secret);
		await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
	}

	// cascade는 값만 바꾸는 저장이라 만료일을 모른다 - 모른다는 것이 "전부 삭제"로 처리되면 안 된다.
	[Fact]
	public async Task Cascade_KeepsOwnKeyExpiration()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var (fixture, _, env, sharedSecretId) = await SaveOwnAndSharedKeyAsync();

		var updated = await fixture.CreateSharedSecretService().UpdateAsync(
			sharedSecretId, null, "v2", expiresAt: null, actorUserId: null);
		Assert.Empty(updated.Failures);

		var session = await fixture.CreateBundleService().LoadForEditAsync(env.Id);
		Assert.Equal("v2", session.Values["SHARED"]);
		Assert.Equal(OwnExpiresAt, session.Expirations["OWN"]);
	}

	[Fact]
	public async Task Detach_ExplainsWhatToDo_WhenReferenceWasNeverSaved()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var (fixture, _, env, _) = await SaveOwnAndSharedKeyAsync();

		var exception = await Assert.ThrowsAsync<InvalidOperationException>(
			() => fixture.CreateReferenceService().DetachAsync(
				env.Id, isOverwriteBundle: false, "NOT_SAVED", actorUserId: null));

		Assert.Contains("먼저 저장", exception.Message);
	}

	[Fact]
	public async Task Detach_InheritsSharedExpiration_AndReturnsIt()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var (fixture, _, env, sharedSecretId) = await SaveOwnAndSharedKeyAsync();
		var sharedExpiresAt = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
		await fixture.CreateSharedSecretService().UpdateAsync(
			sharedSecretId, null, newValue: null, sharedExpiresAt, actorUserId: null);

		var returned = await fixture.CreateReferenceService().DetachAsync(
			env.Id, isOverwriteBundle: false, "SHARED", actorUserId: null);

		Assert.Equal(sharedExpiresAt, returned);
		var session = await fixture.CreateBundleService().LoadForEditAsync(env.Id);
		Assert.Equal(sharedExpiresAt, session.Expirations["SHARED"]);
		Assert.Equal(OwnExpiresAt, session.Expirations["OWN"]);
	}

	[Fact]
	public async Task ConvertingOwnKeyToReference_RemovesItsOwnExpiration()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var (fixture, _, env, sharedSecretId) = await SaveOwnAndSharedKeyAsync();
		var session = await fixture.CreateBundleService().LoadForEditAsync(env.Id);

		Assert.IsType<SaveSuccess>(await fixture.CreateReferenceService().SaveWithReferencesAsync(
			env.Id, session.Values, session.BaseETag, new Dictionary<string, string>(),
			new Dictionary<string, Guid> { ["SHARED"] = sharedSecretId, ["OWN"] = sharedSecretId },
			null, null, SecretBundleKind.Base, new Dictionary<string, DateTimeOffset?>()));

		Assert.Empty((await fixture.CreateBundleService().LoadForEditAsync(env.Id)).Expirations);
	}

	// 정리까지 끝난 App은 다시 정리되지 않으므로, 오브젝트를 되살리면 S3에 영원히 남는다.
	[Fact]
	public async Task PurgedApp_IsSkippedByCascade_AndRejectsSave()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var (fixture, app, env, sharedSecretId) = await SaveOwnAndSharedKeyAsync();
		await using (var db = Fixture.CreateDbContext())
		{
			(await db.Apps.SingleAsync(a => a.Id == app.Id)).DeletedAt = DateTimeOffset.UtcNow.AddDays(-61);
			await db.SaveChangesAsync();
			await AppPurgeService.PurgeEligibleAppsAsync(
				db, fixture.Store, new PrimaryStorageSettingsStore(db, TimeProvider.System),
				new AuditLogger(db, TimeProvider.System), TimeProvider.System, NullLogger.Instance);
		}
		var key = $"{app.Name}/dev.env";
		Assert.Null(await fixture.Store.GetCurrentAsync(TestBucket, key));

		var updated = await fixture.CreateSharedSecretService().UpdateAsync(
			sharedSecretId, null, "v2", expiresAt: null, actorUserId: null);
		Assert.Empty(updated.Failures);
		Assert.IsType<SaveFailed>(await fixture.CreateBundleService().SaveAsync(
			env.Id, new Dictionary<string, string>(), null, new Dictionary<string, string> { ["A"] = "1" }));

		Assert.Null(await fixture.Store.GetCurrentAsync(TestBucket, key));
	}

	// 외부에서 번들이 지워진 상태에서 cascade가 공유 키만 든 번들을 새로 만들면 유실이 가려진다.
	[Fact]
	public async Task Cascade_ReportsFailure_WhenBundleObjectIsMissing()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var (fixture, app, _, sharedSecretId) = await SaveOwnAndSharedKeyAsync();
		var key = $"{app.Name}/dev.env";
		await fixture.Store.DeleteAsync(TestBucket, key);

		var updated = await fixture.CreateSharedSecretService().UpdateAsync(
			sharedSecretId, null, "v2", expiresAt: null, actorUserId: null);

		Assert.Single(updated.Failures);
		Assert.Null(await fixture.Store.GetCurrentAsync(TestBucket, key));
	}

	private static readonly DateTimeOffset OwnExpiresAt = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

	private static async Task<(Fixture Fixture, App App, Env Env, Guid SharedSecretId)>
		SaveOwnAndSharedKeyAsync()
	{
		var fixture = await Fixture.CreateAsync();
		var (app, env) = await fixture.RegisterAppAsync("mixed-" + Guid.NewGuid().ToString("N")[..8]);
		var sharedSecretService = fixture.CreateSharedSecretService();
		var sharedSecretId = await sharedSecretService.CreateAsync(
			"mixed-" + Guid.NewGuid().ToString("N")[..8], null, "v1", expiresAt: null, actorUserId: null);
		await sharedSecretService.GrantAsync(sharedSecretId, app.Id, actorUserId: null);
		Assert.IsType<SaveSuccess>(await fixture.CreateReferenceService().SaveWithReferencesAsync(
			env.Id, new Dictionary<string, string>(), null,
			new Dictionary<string, string> { ["OWN"] = "x" },
			new Dictionary<string, Guid> { ["SHARED"] = sharedSecretId }, null, null, SecretBundleKind.Base,
			new Dictionary<string, DateTimeOffset?> { ["OWN"] = OwnExpiresAt }));
		return (fixture, app, env, sharedSecretId);
	}

	private static Task<bool> IsEnvironmentAvailableAsync() => TestEnvironment.IsPostgresAvailableAsync();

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
			var app = new App { Id = Guid.NewGuid(), Name = appName, CreatedAt = DateTimeOffset.UtcNow };
			var env = new Env { Id = Guid.NewGuid(), AppId = app.Id, Name = EnvName.Dev };
			app.Envs.Add(env);
			db.Apps.Add(app);
			await db.SaveChangesAsync();
			return (app, env);
		}

		public SecretBundleService CreateBundleService() => new(
			CreateDbContext(), Store, Kms, Kms, new AuditLogger(CreateDbContext(), TimeProvider.System),
			new PrimaryStorageSettingsStore(CreateDbContext(), TimeProvider.System), TimeProvider.System);

		public SharedSecretService CreateSharedSecretService() => new(
			CreateDbContext(),
			new AppSecretKeyCipher(CreateDbContext(), Kms, new DataKeyCache(), TimeProvider.System),
			new AuditLogger(CreateDbContext(), TimeProvider.System), CreateBundleService(),
			TimeProvider.System);

		public SharedSecretReferenceService CreateReferenceService() => new(
			CreateDbContext(), CreateBundleService(),
			new AppSecretKeyCipher(CreateDbContext(), Kms, new DataKeyCache(), TimeProvider.System),
			new AuditLogger(CreateDbContext(), TimeProvider.System), TimeProvider.System);

		public static ApplicationDbContext CreateDbContext() =>
			new(new DbContextOptionsBuilder<ApplicationDbContext>()
				.UseNpgsql(PostgresConnectionString).Options);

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
				CmkId = Guid.NewGuid(), Arn = arn, Role = role, Status = CmkStatus.Active,
				CreatedAt = DateTimeOffset.UtcNow,
			});
			await db.SaveChangesAsync();
			return arn;
		}
	}
}
