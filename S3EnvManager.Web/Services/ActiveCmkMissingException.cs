using S3EnvManager.Sops;

namespace S3EnvManager.Web.Services;

public sealed class ActiveCmkMissingException(CmkRole role) : InvalidOperationException(
	$"{role} role의 활성 CMK가 등록되어 있지 않습니다. 관리자가 먼저 CMK를 등록해야 합니다.")
{
	public CmkRole Role { get; } = role;
}
