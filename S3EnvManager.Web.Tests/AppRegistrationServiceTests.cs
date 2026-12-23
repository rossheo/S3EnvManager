using Microsoft.EntityFrameworkCore;
using S3EnvManager.Database;
using S3EnvManager.Database.Models;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

/// <summary>회귀 방지: AppNameValidator가 없으면 등록은 성공하고 나중 자격증명 발급 시점에야
/// 원인 파악 어려운 AWS ValidationException으로 표면화됐다.</summary>
public class AppRegistrationServiceTests
{
	private const string PostgresConnectionString =
		"Host=localhost;Port=55432;Database=s3envmanagerdb;Username=postgres;Password=postgres";

	[Fact]
	public async Task RegisterAsync_RejectsInvalidName_AndPersistsNothing()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		var invalidName = "invalid app/name " + Guid.NewGuid().ToString("N")[..8];
		var service = CreateService();

		await Assert.ThrowsAsync<InvalidAppNameException>(() => service.RegisterAsync(invalidName));

		await using var db = CreateDbContext();
		Assert.False(await db.Apps.AnyAsync(a => a.Name == invalidName));
	}

	// S3 경로가 App 이름이라, 정리 전에 이름을 다시 쓰면 옛 App의 정리가 새 App의 시크릿을 지운다.
	[Fact]
	public async Task RegisterAsync_AllowsDeletedAppsName_OnlyAfterPurge()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		await new PrimaryStorageSettingsStore(CreateDbContext(), TimeProvider.System)
			.SaveAsync(null, "fake-bucket");
		var name = "reuse-" + Guid.NewGuid().ToString("N")[..8];
		var first = await CreateService().RegisterAsync(name);

		var inUse = await Assert.ThrowsAsync<AppNameAlreadyExistsException>(
			() => CreateService().RegisterAsync(name));
		Assert.Contains("이미 사용 중", inUse.Message);

		await UpdateAppAsync(first.Id, app => app.DeletedAt = DateTimeOffset.UtcNow);
		var pendingPurge = await Assert.ThrowsAsync<AppNameAlreadyExistsException>(
			() => CreateService().RegisterAsync(name));
		Assert.Contains("60일", pendingPurge.Message);

		await UpdateAppAsync(first.Id, app => app.PurgedAt = DateTimeOffset.UtcNow);
		var second = await CreateService().RegisterAsync(name);
		Assert.NotEqual(first.Id, second.Id);

		// 화면의 검사를 우회해도 DB가 정리 전 이름의 중복을 막아야 한다.
		await using var db = CreateDbContext();
		db.Apps.Add(new App { Id = Guid.NewGuid(), Name = name, CreatedAt = DateTimeOffset.UtcNow });
		await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
	}

	private static async Task UpdateAppAsync(Guid appId, Action<App> update)
	{
		await using var db = CreateDbContext();
		update(await db.Apps.SingleAsync(a => a.Id == appId));
		await db.SaveChangesAsync();
	}

	// 이름 검증이 AWS 호출보다 먼저 일어나므로 아래 인프라 의존은 생성자를 채우는 용도일 뿐이다.
	private static AppRegistrationService CreateService() =>
		new(
			CreateDbContext(),
			new BucketSelfHealService(
				new FakeBucketComplianceOperations(),
				new AuditLogger(CreateDbContext(), TimeProvider.System),
				TimeProvider.System),
			new BucketHealthStatusStore(),
			new PrimaryStorageSettingsStore(CreateDbContext(), TimeProvider.System),
			new AuditLogger(CreateDbContext(), TimeProvider.System),
			TimeProvider.System);

	private static Task<bool> IsEnvironmentAvailableAsync() => TestEnvironment.IsPostgresAvailableAsync();

	private static ApplicationDbContext CreateDbContext() =>
		new(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(PostgresConnectionString).Options);
}
