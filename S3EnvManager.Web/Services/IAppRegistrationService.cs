using S3EnvManager.Database.Models;

namespace S3EnvManager.Web.Services;

public interface IAppRegistrationService
{
	// 이름이 이미 쓰이고 있거나 버킷에 접근할 수 없으면 등록 전체를 되돌리고 예외를 던진다.
	Task<App> RegisterAsync(
		string name, string? actorUserId = null, CancellationToken cancellationToken = default);

	Task<List<App>> ListActiveAsync(CancellationToken cancellationToken = default);
}

public sealed class AppNameAlreadyExistsException(string name, bool isPendingPurge = false)
	: Exception(isPendingPurge
		? $"App 이름 '{name}'은(는) 삭제된 App이 쓰던 이름입니다. 삭제 후 " +
			$"{AppPurgeService.RetentionPeriod.TotalDays:0}일이 지나 저장된 시크릿이 정리되면 다시 쓸 수 있습니다."
		: $"App 이름 '{name}'은(는) 이미 사용 중입니다.");

public sealed class InvalidAppNameException(string reason) : Exception(reason);