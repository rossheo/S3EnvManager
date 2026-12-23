using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace S3EnvManager.Web.Components.Account;

/// <summary>로그인된 상태로 열린 회로가 재검증에 실패하면(계정 잠금/역할 변경) 이후 동작을 막는다.
/// 재검증 실패는 인증 상태를 익명으로 바꿀 뿐이고, Routes가 정적으로 렌더되어 열린 화면에서는
/// [Authorize]가 다시 평가되지 않는다 - 막지 않으면 열어 둔 탭에서 저장/조회가 계속된다.</summary>
public sealed class RevokedSessionCircuitHandler(
	AuthenticationStateProvider authenticationStateProvider, NavigationManager navigationManager,
	ILogger<RevokedSessionCircuitHandler> logger)
	: CircuitHandler, IDisposable
{
	private bool _wasAuthenticated;

	public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
	{
		await IsRevokedAsync();
		authenticationStateProvider.AuthenticationStateChanged += OnAuthenticationStateChanged;
	}

	// 실제 차단은 여기다 - 아래의 로그인 화면 이동은 클라이언트가 무시할 수 있다.
	public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
		Func<CircuitInboundActivityContext, Task> next) =>
		async context =>
		{
			if (!await IsRevokedAsync())
			{
				await next(context);
			}
		};

	public void Dispose() =>
		authenticationStateProvider.AuthenticationStateChanged -= OnAuthenticationStateChanged;

	// 처음부터 익명으로 열린 회로는 막지 않는다.
	private async Task<bool> IsRevokedAsync()
	{
		var state = await authenticationStateProvider.GetAuthenticationStateAsync();
		var isAuthenticated = state.User.Identity?.IsAuthenticated == true;
		_wasAuthenticated |= isAuthenticated;
		return _wasAuthenticated && !isAuthenticated;
	}

	private void OnAuthenticationStateChanged(Task<AuthenticationState> stateTask) =>
		_ = RedirectIfRevokedAsync();

	private async Task RedirectIfRevokedAsync()
	{
		try
		{
			if (await IsRevokedAsync())
			{
				// 쿠키도 같은 이유로 거부되므로 새로고침하면 로그인 화면으로 간다.
				navigationManager.Refresh(forceReload: true);
			}
		}
		catch (Exception ex)
		{
			// 이동하지 못해도 이후 동작은 이미 막혀 있다(연결이 끊긴 탭 등).
			logger.LogDebug(ex, "세션이 회수된 회로를 새로고침하지 못했습니다.");
		}
	}
}
