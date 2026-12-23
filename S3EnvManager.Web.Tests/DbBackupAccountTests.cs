using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using S3EnvManager.Database;
using S3EnvManager.Database.Models;
using S3EnvManager.Sops;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

/// <summary>Postgres 권한/GRANT/인증 자체를 검증하는 테스트라 AWS와 무관하다(KMS는
/// 비밀번호 암호화에만 부수적으로 쓰여 fake로 대체).</summary>
public class DbBackupAccountTests
{
	private const string PostgresConnectionString =
		"Host=localhost;Port=55432;Database=s3envmanagerdb;Username=postgres;Password=postgres";

	[Fact]
	public async Task EnsureAsync_CreatesReadOnlyRole_ThatCanSelectButNotWrite()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		await using var db = CreateDbContext();
		var kms = new FakeKmsKeyOperations();
		await EnsureActiveAdminCmkAsync(db);

		var service = new DbBackupAccountService(
			CreateDbContext(), CreateSecretKeyCipher(kms),
			new AuditLogger(CreateDbContext(), TimeProvider.System),
			NullLogger<DbBackupAccountService>.Instance, TimeProvider.System);

		// 역할을 우선 존재시킨 뒤 시퀀스 권한을 명시적으로 걷어낸다 - 공유 DB에서 이전 실행이나
		// 수동 GRANT가 남긴 권한 때문에 아래 검증이 "우연히" 통과하는 것을 막기 위한 결정적 셋업이다.
		await service.RotateNowAsync();
		await using (var revokeConn = new NpgsqlConnection(PostgresConnectionString))
		{
			await revokeConn.OpenAsync();
			await using var revokeCmd = new NpgsqlCommand(
				"REVOKE SELECT ON ALL SEQUENCES IN SCHEMA public FROM \"s3envmanager_backup_readonly\"",
				revokeConn);
			await revokeCmd.ExecuteNonQueryAsync();
		}

		// RotateNowAsync는 EnsureAsync와 달리 "이미 자격증명이 있으면 건너뛴다" 가드가 없어
		// GRANT 블록이 매번 재실행된다 - 방금 걷어낸 시퀀스 권한이 여기서 재부여되어야 한다.
		await service.RotateNowAsync();

		var info = await service.GetCurrentAsync();
		Assert.NotNull(info);
		var password = await service.RevealCurrentPasswordAsync();

		var builder = new NpgsqlConnectionStringBuilder(PostgresConnectionString)
		{
			Username = info!.Username,
			Password = password,
		};
		await using var readOnlyConnection = new NpgsqlConnection(builder.ConnectionString);
		await readOnlyConnection.OpenAsync();

		await using (var selectCmd = new NpgsqlCommand("SELECT COUNT(*) FROM \"Apps\"", readOnlyConnection))
		{
			var count = await selectCmd.ExecuteScalarAsync();
			Assert.NotNull(count);
		}

		// identity 컬럼의 시퀀스는 테이블과 별도 오브젝트라 별도 GRANT가 필요하다 - pg_dump가
		// 이걸 놓치면 "missing SELECT on ..._seq"로 실패한다.
		await using (var seqCmd = new NpgsqlCommand(
			"SELECT last_value FROM \"AspNetRoleClaims_Id_seq\"", readOnlyConnection))
		{
			var lastValue = await seqCmd.ExecuteScalarAsync();
			Assert.NotNull(lastValue);
		}

		await using (var insertCmd = new NpgsqlCommand(
			"INSERT INTO \"Apps\" (\"Id\", \"Name\", \"Bucket\", \"CreatedAt\") " +
			"VALUES (gen_random_uuid(), 'should-fail', 'x', now())",
			readOnlyConnection))
		{
			await Assert.ThrowsAsync<PostgresException>(() => insertCmd.ExecuteNonQueryAsync());
		}
	}

	[Fact]
	public async Task RotateNowAsync_RotatesPassword_OldPasswordStopsWorking()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		await using var db = CreateDbContext();
		var kms = new FakeKmsKeyOperations();
		await EnsureActiveAdminCmkAsync(db);

		var service = new DbBackupAccountService(
			CreateDbContext(), CreateSecretKeyCipher(kms),
			new AuditLogger(CreateDbContext(), TimeProvider.System),
			NullLogger<DbBackupAccountService>.Instance, TimeProvider.System);
		await service.RotateNowAsync();
		var info1 = await service.GetCurrentAsync();
		var password1 = await service.RevealCurrentPasswordAsync();

		await service.RotateNowAsync();
		var info2 = await service.GetCurrentAsync();
		var password2 = await service.RevealCurrentPasswordAsync();

		Assert.Equal(info1!.Username, info2!.Username);
		Assert.NotEqual(password1, password2);
		Assert.True(info2.RotatedAt >= info1.RotatedAt);

		var oldBuilder = new NpgsqlConnectionStringBuilder(PostgresConnectionString)
			{ Username = info1.Username, Password = password1 };
		await using var oldConnection = new NpgsqlConnection(oldBuilder.ConnectionString);
		await Assert.ThrowsAsync<PostgresException>(() => oldConnection.OpenAsync());

		var newBuilder = new NpgsqlConnectionStringBuilder(PostgresConnectionString)
			{ Username = info2.Username, Password = password2 };
		await using var newConnection = new NpgsqlConnection(newBuilder.ConnectionString);
		await newConnection.OpenAsync();
	}

	// 저장이 실패했는데 실제 비밀번호만 바뀌면, 화면의 비밀번호로는 접속할 수 없게 된다.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RotateNowAsync_KeepsOldPasswordWorking_WhenRotationFails(bool failOnEncrypt)
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		await using var db = CreateDbContext();
		await EnsureActiveAdminCmkAsync(db);
		var kms = new FakeKmsKeyOperations();
		DbBackupAccountService CreateService(IAppSecretKeyCipher cipher) => new(
			CreateDbContext(), cipher, new AuditLogger(CreateDbContext(), TimeProvider.System),
			NullLogger<DbBackupAccountService>.Instance, TimeProvider.System);
		var service = CreateService(CreateSecretKeyCipher(kms));
		await service.RotateNowAsync();
		var before = await service.RevealCurrentPasswordAsync();

		await Assert.ThrowsAnyAsync<Exception>(
			() => CreateService(new BrokenCipher(failOnEncrypt)).RotateNowAsync());

		Assert.Equal(before, await service.RevealCurrentPasswordAsync());
		var builder = new NpgsqlConnectionStringBuilder(PostgresConnectionString)
		{
			Username = "s3envmanager_backup_readonly", Password = before, Pooling = false,
		};
		await using var connection = new NpgsqlConnection(builder.ConnectionString);
		await connection.OpenAsync();
	}

	// 암호화에서 실패하거나, 존재하지 않는 데이터 키 ID를 돌려줘 ALTER ROLE 뒤의 저장(FK)에서 실패하게 한다.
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

	// SQL 텍스트는 EF Information 로그에 그대로 남는다.
	[Fact]
	public async Task RotateNowAsync_DoesNotWritePlaintextPasswordToSqlLog()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		await using (var setupDb = CreateDbContext())
		{
			await EnsureActiveAdminCmkAsync(setupDb);
		}

		var log = new System.Text.StringBuilder();
		await using var db = new ApplicationDbContext(
			new DbContextOptionsBuilder<ApplicationDbContext>()
				.UseNpgsql(PostgresConnectionString)
				.LogTo(line => log.AppendLine(line), LogLevel.Information).Options);
		var service = new DbBackupAccountService(
			db, CreateSecretKeyCipher(new FakeKmsKeyOperations()),
			new AuditLogger(CreateDbContext(), TimeProvider.System),
			NullLogger<DbBackupAccountService>.Instance, TimeProvider.System);
		await service.RotateNowAsync();
		var password = await service.RevealCurrentPasswordAsync();

		Assert.Contains("WITH PASSWORD 'SCRAM-SHA-256$", log.ToString(), StringComparison.Ordinal);
		Assert.DoesNotContain(password, log.ToString(), StringComparison.Ordinal);
	}

	[Fact]
	public async Task EnsureAsync_DoesNotThrow_WhenRoleWasAlreadyCreatedConcurrently()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		await using var db = CreateDbContext();
		var kms = new FakeKmsKeyOperations();
		await EnsureActiveAdminCmkAsync(db);

		// roleExists 확인과 CREATE ROLE 사이의 경쟁으로 다른 인스턴스가 먼저 만들었을 때를 흉내낸다.
		await using (var conn = new NpgsqlConnection(PostgresConnectionString))
		{
			await conn.OpenAsync();
			try
			{
				await using var createCmd = new NpgsqlCommand(
					"CREATE ROLE \"s3envmanager_backup_readonly\" LOGIN", conn);
				await createCmd.ExecuteNonQueryAsync();
			}
			catch (PostgresException ex) when (ex.SqlState == "42710")
			{
				// 이미 있으면 그대로 진행 - 검증하려는 상황(이미 존재하는 역할) 자체다.
			}
		}

		var service = new DbBackupAccountService(
			CreateDbContext(), CreateSecretKeyCipher(kms),
			new AuditLogger(CreateDbContext(), TimeProvider.System),
			NullLogger<DbBackupAccountService>.Instance, TimeProvider.System);
		await service.EnsureAsync();

		var info = await service.GetCurrentAsync();
		Assert.NotNull(info);
	}

	[Fact]
	public async Task EnsureAsync_DoesNotRotate_WhenCredentialAlreadyExists()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		await using var db = CreateDbContext();
		var kms = new FakeKmsKeyOperations();
		await EnsureActiveAdminCmkAsync(db);

		var service = new DbBackupAccountService(
			CreateDbContext(), CreateSecretKeyCipher(kms),
			new AuditLogger(CreateDbContext(), TimeProvider.System),
			NullLogger<DbBackupAccountService>.Instance, TimeProvider.System);
		await service.EnsureAsync();
		var info1 = await service.GetCurrentAsync();
		var password1 = await service.RevealCurrentPasswordAsync();

		// 재기동을 흉내낸다 - pg_dump 자동화가 참조하는 비밀번호가 예고 없이 stale해지면 안 된다.
		await service.EnsureAsync();
		var info2 = await service.GetCurrentAsync();
		var password2 = await service.RevealCurrentPasswordAsync();

		Assert.Equal(info1!.RotatedAt, info2!.RotatedAt);
		Assert.Equal(password1, password2);
	}

	[Fact]
	public async Task EnsureAsync_ReappliesGrants_WhenPermissionsDriftedButCredentialAlreadyExists()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		await using var db = CreateDbContext();
		var kms = new FakeKmsKeyOperations();
		await EnsureActiveAdminCmkAsync(db);

		var service = new DbBackupAccountService(
			CreateDbContext(), CreateSecretKeyCipher(kms),
			new AuditLogger(CreateDbContext(), TimeProvider.System),
			NullLogger<DbBackupAccountService>.Instance, TimeProvider.System);
		await service.EnsureAsync();
		var infoBefore = await service.GetCurrentAsync();
		var passwordBefore = await service.RevealCurrentPasswordAsync();

		// 운영 중 수동 REVOKE나 스키마 변경으로 권한이 드리프트된 상황을 흉내낸다.
		await using (var revokeConn = new NpgsqlConnection(PostgresConnectionString))
		{
			await revokeConn.OpenAsync();
			await using var revokeCmd = new NpgsqlCommand(
				"REVOKE SELECT ON ALL SEQUENCES IN SCHEMA public FROM \"s3envmanager_backup_readonly\"",
				revokeConn);
			await revokeCmd.ExecuteNonQueryAsync();
		}

		// 자격증명은 이미 있으므로(alreadyExists) 비밀번호는 건드리지 않되, GRANT는 재부여돼야 한다.
		await service.EnsureAsync();
		var infoAfter = await service.GetCurrentAsync();
		var passwordAfter = await service.RevealCurrentPasswordAsync();

		Assert.Equal(infoBefore!.RotatedAt, infoAfter!.RotatedAt);
		Assert.Equal(passwordBefore, passwordAfter);

		var builder = new NpgsqlConnectionStringBuilder(PostgresConnectionString)
		{
			Username = infoAfter.Username,
			Password = passwordAfter,
		};
		await using var readOnlyConnection = new NpgsqlConnection(builder.ConnectionString);
		await readOnlyConnection.OpenAsync();
		await using var seqCmd = new NpgsqlCommand(
			"SELECT last_value FROM \"AspNetRoleClaims_Id_seq\"", readOnlyConnection);
		var lastValue = await seqCmd.ExecuteScalarAsync();
		Assert.NotNull(lastValue);
	}

	[Fact]
	public async Task RevealAndRotate_LogWhoDidIt()
	{
		if (!await IsEnvironmentAvailableAsync())
		{
			return;
		}

		await using var db = CreateDbContext();
		var kms = new FakeKmsKeyOperations();
		await EnsureActiveAdminCmkAsync(db);

		var service = new DbBackupAccountService(
			CreateDbContext(), CreateSecretKeyCipher(kms),
			new AuditLogger(CreateDbContext(), TimeProvider.System),
			NullLogger<DbBackupAccountService>.Instance, TimeProvider.System);
		await service.EnsureAsync();
		var info = await service.GetCurrentAsync();

		var actorUserId = "user-" + Guid.NewGuid().ToString("N")[..8];
		await service.RevealCurrentPasswordAsync(actorUserId);
		await service.RotateNowAsync(actorUserId);

		await using var verifyDb = CreateDbContext();
		Assert.Equal(1, await verifyDb.AuditLogs.CountAsync(a =>
			a.EventType == AuditEventTypes.DbBackupAccountRotated && a.ActorUserId == actorUserId));
		var revealLog = await verifyDb.AuditLogs.SingleAsync(a =>
			a.EventType == AuditEventTypes.DbBackupAccountPasswordRevealed && a.ActorUserId == actorUserId);
		Assert.Contains(info!.Username, revealLog.Details, StringComparison.Ordinal);
		Assert.DoesNotContain("password", revealLog.Details, StringComparison.OrdinalIgnoreCase);
	}

	private static async Task EnsureActiveAdminCmkAsync(ApplicationDbContext db)
	{
		var hasActive = await db.CmkRegistrations.AsNoTracking()
			.AnyAsync(c => c.Role == CmkRole.Admin && c.Status == CmkStatus.Active);
		if (hasActive)
		{
			return;
		}

		var arn = $"arn:aws:kms:ap-northeast-2:000000000000:key/fake-{Guid.NewGuid():N}";
		db.CmkRegistrations.Add(new CmkRegistration
		{
			CmkId = Guid.NewGuid(),
			Arn = arn,
			Role = CmkRole.Admin,
			Status = CmkStatus.Active,
			CreatedAt = DateTimeOffset.UtcNow,
		});
		await db.SaveChangesAsync();
	}

	private static Task<bool> IsEnvironmentAvailableAsync() => TestEnvironment.IsPostgresAvailableAsync();

	private static ApplicationDbContext CreateDbContext() =>
		new(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(PostgresConnectionString).Options);

	private static IAppSecretKeyCipher CreateSecretKeyCipher(FakeKmsKeyOperations kms) =>
		new AppSecretKeyCipher(CreateDbContext(), kms, new DataKeyCache(), TimeProvider.System);
}
