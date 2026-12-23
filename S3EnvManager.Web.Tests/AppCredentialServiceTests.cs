using Microsoft.EntityFrameworkCore;
using S3EnvManager.Database;
using S3EnvManager.Database.Models;
using S3EnvManager.Sops;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

/// <summary>실 IAM 인증/권한 경계 검증은 fake로는 의미가 없어 제외했다(실AWS 필요).</summary>
public class AppCredentialServiceTests
{
	private const string PostgresConnectionString =
		"Host=localhost;Port=55432;Database=s3envmanagerdb;Username=postgres;Password=postgres";
	private const string TestBucket = "fake-bucket";

	[Fact]
	public async Task IssueAsync_ReturnsWorkingCredential_ThatCanBeRevealedAgain()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var appName = "cred-" + Guid.NewGuid().ToString("N")[..8];
		var (app, env) = await fixture.RegisterAppAsync(appName);

		var bundleService = fixture.CreateSecretBundleService();
		var secretValues = new Dictionary<string, string> { ["FOO"] = "bar" };
		var saveOutcome = await bundleService.SaveAsync(
			env.Id, new Dictionary<string, string>(), null, secretValues);
		Assert.IsType<SaveSuccess>(saveOutcome);

		var credentialService = fixture.CreateCredentialService();
		var (credential, secretAccessKey) = await credentialService.IssueAsync(app.Id);
		Assert.False(string.IsNullOrWhiteSpace(credential.AccessKeyId));
		Assert.False(string.IsNullOrWhiteSpace(secretAccessKey));

		var revealed = await credentialService.RevealAsync(credential.Id);
		Assert.Equal(secretAccessKey, revealed);
	}

	[Fact]
	public async Task RevokeAsync_MarksCredentialRevoked_AndDeletesTheAccessKey()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var appName = "revoke-" + Guid.NewGuid().ToString("N")[..8];
		var (app, _) = await fixture.RegisterAppAsync(appName);

		var credentialService = fixture.CreateCredentialService();
		var (credential, _) = await credentialService.IssueAsync(app.Id);
		Assert.Contains(credential.AccessKeyId, fixture.Provisioner.Users[appName].AccessKeyIds);

		await credentialService.RevokeAsync(credential.Id);

		Assert.DoesNotContain(credential.AccessKeyId, fixture.Provisioner.Users[appName].AccessKeyIds);

		var list = await credentialService.ListAsync(app.Id);
		var stored = Assert.Single(list);
		Assert.NotNull(stored.RevokedAt);
	}

	[Fact]
	public async Task IssueAsync_RejectsDeletedApp_WithoutTouchingIam()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var appName = "deleted-" + Guid.NewGuid().ToString("N")[..8];
		var (app, _) = await fixture.RegisterAppAsync(appName);
		await using (var db = Fixture.CreateDbContext())
		{
			(await db.Apps.SingleAsync(a => a.Id == app.Id)).DeletedAt = DateTimeOffset.UtcNow;
			await db.SaveChangesAsync();
		}

		await Assert.ThrowsAsync<InvalidOperationException>(
			() => fixture.CreateCredentialService().IssueAsync(app.Id));

		Assert.False(fixture.Provisioner.Users.ContainsKey(appName));
	}

	// 저장하지 못한 키는 화면에 나타나지 않아 폐기할 수 없고 IAM 키 한도만 차지한다.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task IssueAsync_RevokesIssuedKey_WhenItCannotBeStored(bool failOnEncrypt)
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var appName = "orphan-" + Guid.NewGuid().ToString("N")[..8];
		var (app, _) = await fixture.RegisterAppAsync(appName);
		await using var db = Fixture.CreateDbContext();
		var service = new AppCredentialService(
			db, fixture.Provisioner, new BrokenCipher(failOnEncrypt),
			new AuditLogger(db, TimeProvider.System),
			new PrimaryStorageSettingsStore(db, TimeProvider.System), TimeProvider.System);

		await Assert.ThrowsAnyAsync<Exception>(() => service.IssueAsync(app.Id));

		Assert.Empty(fixture.Provisioner.Users[appName].AccessKeyIds);
		Assert.Empty(await service.ListAsync(app.Id));
		// 실패한 행이 남아 있으면 같은 컨텍스트의 다음 저장이 함께 실패한다.
		Assert.False(db.ChangeTracker.HasChanges());
	}

	// 이름을 재사용한 App의 이력에 옛 App의 버전이 섞이면 안 된다.
	// 옛 App이 없다면 App 등록보다 오래된 버전(DB 재구축 후 재등록 등)도 숨기지 않는다.
	[Theory]
	[InlineData(true, 1)]
	[InlineData(false, 2)]
	public async Task ListHistoryAsync_ExcludesOnlyVersionsOfPurgedPreviousOwner(
		bool hasPreviousOwner, Int32 expectedCount)
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var fixture = await Fixture.CreateAsync();
		var appName = "history-" + Guid.NewGuid().ToString("N")[..8];
		var store = new FakeSecretObjectStore();
		var old = await store.PutAsync(TestBucket, $"{appName}/dev.env", "old", expectedETag: null);
		await Task.Delay(50);
		if (hasPreviousOwner)
		{
			await using var db = Fixture.CreateDbContext();
			db.Apps.Add(new App
			{
				Id = Guid.NewGuid(),
				Name = appName,
				CreatedAt = DateTimeOffset.UtcNow.AddDays(-100),
				DeletedAt = DateTimeOffset.UtcNow,
				PurgedAt = DateTimeOffset.UtcNow,
			});
			await db.SaveChangesAsync();
			await Task.Delay(50);
		}
		var (_, env) = await fixture.RegisterAppAsync(appName);
		await store.PutAsync(TestBucket, $"{appName}/dev.env", "new", old.ETag);

		var history = await fixture.CreateSecretBundleService(store).ListHistoryAsync(env.Id);

		Assert.Equal(expectedCount, history.Count);
		Assert.True(history[0].IsLatest);
	}

	// 암호화에서 실패하거나, 존재하지 않는 데이터 키 ID를 돌려줘 DB 저장(FK)에서 실패하게 한다.
	private sealed class BrokenCipher(bool failOnEncrypt) : IAppSecretKeyCipher
	{
		public Task<(byte[] Ciphertext, Guid DataKeyId)> EncryptAsync(
			string secretKey, CancellationToken cancellationToken = default) =>
			failOnEncrypt
				? throw new InvalidOperationException("KMS 오류 흉내")
				: Task.FromResult((new byte[] { 1 }, Guid.NewGuid()));

		public Task<string> DecryptAsync(
			byte[] ciphertext, Guid dataKeyId, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();
	}

	private static Task<bool> IsEnvironmentAvailableAsync() => TestEnvironment.IsPostgresAvailableAsync();

	private sealed class Fixture
	{
		public FakeAppCredentialProvisioner Provisioner { get; } = new();
		public FakeKmsKeyOperations Kms { get; } = new();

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
			var envs = new[] { EnvName.Dev, EnvName.Staging, EnvName.Product }
				.Select(n => new Env { Id = Guid.NewGuid(), AppId = app.Id, Name = n });
			foreach (var e in envs)
			{
				app.Envs.Add(e);
			}
			db.Apps.Add(app);
			await db.SaveChangesAsync();
			return (app, app.Envs.Single(e => e.Name == EnvName.Dev));
		}

		public SecretBundleService CreateSecretBundleService(ISecretObjectStore? store = null) =>
			new(
				CreateDbContext(), store ?? new FakeSecretObjectStore(), Kms, Kms,
				new AuditLogger(CreateDbContext(), TimeProvider.System),
				new PrimaryStorageSettingsStore(CreateDbContext(), TimeProvider.System),
				TimeProvider.System);

		public AppCredentialService CreateCredentialService()
		{
			var db = CreateDbContext();
			var cache = new DataKeyCache();
			return new AppCredentialService(
				db, Provisioner, new AppSecretKeyCipher(db, Kms, cache, TimeProvider.System),
				new AuditLogger(db, TimeProvider.System),
				new PrimaryStorageSettingsStore(CreateDbContext(), TimeProvider.System),
				TimeProvider.System);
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

		public static ApplicationDbContext CreateDbContext() =>
			new(
				new DbContextOptionsBuilder<ApplicationDbContext>()
					.UseNpgsql(PostgresConnectionString).Options);
	}
}
