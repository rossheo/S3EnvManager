namespace S3EnvManager.Web.Components.Account;

internal static class SessionRevalidation
{
	/// <summary>계정 잠금/역할 변경이 이미 로그인된 쿠키와 열린 회로에 반영되기까지의 최대 지연.
	/// 기본값(30분)은 권한 회수에는 너무 길다.</summary>
	public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
}
