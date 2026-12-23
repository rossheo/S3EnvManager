using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using S3EnvManager.Database;
using S3EnvManager.Database.Models;

namespace S3EnvManager.Web.Services;

/// <summary>D-Day를 설정한 사용자마다 만료가 임박한(또는 이미 지난) 키를 모아 Discord로 알린다.
/// 재전송 정책은 매일 리마인드 - 중복 전송 방지 추적은 없다(사용자 명시적 요청).</summary>
public static class KeyExpirationNotificationService
{
	public static async Task CheckAndNotifyAsync(
		ApplicationDbContext db,
		IDiscordNotifier notifier,
		IDataProtectionProvider dataProtectionProvider,
		TimeProvider timeProvider,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		var now = timeProvider.GetUtcNow();
		var protector = dataProtectionProvider.CreateProtector(
			IUserNotificationSettingsService.ProtectorPurpose);

		// 알림에는 전체 App/키 이름이 담기므로 App 화면을 볼 수 있는 역할에게만 보낸다. 강등되거나 관리자가
		// 잠근 계정도 예전에 등록한 웹훅이 남아 있을 수 있어 발송 시점에 확인한다. 비밀번호 오류로 인한
		// 짧은 자동 잠금 때문에 그날 알림이 빠지지 않도록, 하루 넘게 남은 잠금만 관리자 잠금으로 본다.
		var lockedByAdminAfter = now.AddDays(1);
		var candidates = await db.UserNotificationSettings.AsNoTracking()
			.Where(s => s.NotifyDaysBeforeExpiration != null && s.ProtectedDiscordWebhookUrl != null)
			.Where(s => db.UserRoles
				.Where(ur => ur.UserId == s.UserId)
				.Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => r.Name)
				.Any(name => name == IdentityRoleNames.Administrator || name == IdentityRoleNames.Member))
			.Where(s => !db.Users.Any(u => u.Id == s.UserId && u.LockoutEnd > lockedByAdminAfter))
			.ToListAsync(cancellationToken).ConfigureAwait(false);

		foreach (var settings in candidates)
		{
			var enabled = await IsKeyExpirationAlertEnabledAsync(db, settings.UserId, cancellationToken)
				.ConfigureAwait(false);
			if (!enabled)
			{
				continue;
			}

			var cutoff = now.AddDays(settings.NotifyDaysBeforeExpiration!.Value);
			var expiring = await db.KeyExpirations.AsNoTracking()
				.Where(k => k.ExpiresAt <= cutoff)
				.Join(db.Envs.AsNoTracking(), k => k.EnvId, e => e.Id, (k, e) => new { k, e })
				.Join(
					db.Apps.AsNoTracking().Where(a => a.DeletedAt == null),
					ke => ke.e.AppId, a => a.Id, (ke, a) => new
				{
					ke.k.KeyName,
					ke.k.ExpiresAt,
					ke.k.IsOverwriteBundle,
					AppName = a.Name,
					EnvName = ke.e.Name,
				})
				.OrderBy(x => x.ExpiresAt)
				.ToListAsync(cancellationToken).ConfigureAwait(false);

			// 공유 시크릿은 참조하는 Env마다 개별 KeyExpiration을 두지 않으므로(중복 알림 방지),
			// 여기서 SharedSecret.ExpiresAt을 직접 스캔해 같은 메시지에 병합한다.
			var expiringSharedSecrets = await db.SharedSecrets.AsNoTracking()
				.Where(s => s.ExpiresAt != null && s.ExpiresAt <= cutoff)
				.OrderBy(s => s.ExpiresAt)
				.ToListAsync(cancellationToken).ConfigureAwait(false);

			if (expiring.Count == 0 && expiringSharedSecrets.Count == 0)
			{
				continue;
			}

			var lines = expiring.Select(x =>
			{
				var dDayText = FormatDDay(x.ExpiresAt, now);
				var bundle = x.IsOverwriteBundle ? "(overwrite)" : "";
				return $"- {x.AppName}/{x.EnvName.ToObjectSegment()}{bundle} {x.KeyName}: " +
					$"{x.ExpiresAt:yyyy-MM-dd} ({dDayText})";
			});
			var sharedLines = expiringSharedSecrets.Select(s =>
			{
				var dDayText = FormatDDay(s.ExpiresAt!.Value, now);
				return $"- [공유] {s.Name}: {s.ExpiresAt:yyyy-MM-dd} ({dDayText})";
			});
			var content = $"**키 만료 알림** (D-Day {settings.NotifyDaysBeforeExpiration}일 설정)\n" +
				string.Join("\n", lines.Concat(sharedLines));

			string webhookUrl;
			try
			{
				webhookUrl = protector.Unprotect(settings.ProtectedDiscordWebhookUrl!);
			}
			catch (CryptographicException ex)
			{
				// 키링이 바뀌어 못 읽는 웹훅 하나가 다른 사용자의 알림까지 막으면 안 된다.
				logger.LogWarning(ex,
					"사용자 {UserId}의 Discord 웹훅을 복호화하지 못해 만료 알림을 건너뜁니다.", settings.UserId);
				continue;
			}
			await notifier.SendAsync(webhookUrl, content, cancellationToken).ConfigureAwait(false);
		}
	}

	private static string FormatDDay(DateTimeOffset expiresAt, DateTimeOffset now)
	{
		var daysLeft = (Int32)Math.Floor((expiresAt - now).TotalDays);
		return daysLeft < 0 ? $"D+{-daysLeft}(만료됨)" : $"D-{daysLeft}";
	}

	private static async Task<bool> IsKeyExpirationAlertEnabledAsync(
		ApplicationDbContext db, string userId, CancellationToken cancellationToken)
	{
		var stored = await db.UserNotificationAlertSwitches.AsNoTracking()
			.Where(s => s.UserId == userId && s.AlertType == UserNotificationAlertTypes.KeyExpiration)
			.Select(s => (bool?)s.Enabled)
			.SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
		return stored ?? true; // UserNotificationAlertTypes.Known의 KeyExpiration 기본값(true)과 일치.
	}
}
