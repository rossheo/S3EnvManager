using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Logging.Abstractions;
using S3EnvManager.Web.Components.Account;

namespace S3EnvManager.Web.Tests;

public class RevokedSessionCircuitHandlerTests
{
	[Fact]
	public async Task BlocksInboundActivity_AndReloads_AfterAuthenticatedCircuitTurnsAnonymous()
	{
		var auth = new StubAuthenticationStateProvider(isAuthenticated: true);
		var navigation = new StubNavigationManager();
		using var handler = CreateHandler(auth, navigation);
		await handler.OnCircuitOpenedAsync(null!, CancellationToken.None);

		var handled = 0;
		var inbound = handler.CreateInboundActivityHandler(_ =>
		{
			handled++;
			return Task.CompletedTask;
		});
		await inbound(null!);
		Assert.Equal(1, handled);

		auth.Set(isAuthenticated: false);
		await inbound(null!);

		Assert.Equal(1, handled);
		Assert.True(navigation.Reloaded);
	}

	[Fact]
	public async Task AllowsCircuitThatStartedAnonymous()
	{
		var auth = new StubAuthenticationStateProvider(isAuthenticated: false);
		var navigation = new StubNavigationManager();
		using var handler = CreateHandler(auth, navigation);
		await handler.OnCircuitOpenedAsync(null!, CancellationToken.None);

		var handled = false;
		await handler.CreateInboundActivityHandler(_ =>
		{
			handled = true;
			return Task.CompletedTask;
		})(null!);

		Assert.True(handled);
		Assert.False(navigation.Reloaded);
	}

	private static RevokedSessionCircuitHandler CreateHandler(
		AuthenticationStateProvider auth, NavigationManager navigation) =>
		new(auth, navigation, NullLogger<RevokedSessionCircuitHandler>.Instance);

	private sealed class StubAuthenticationStateProvider(bool isAuthenticated) : AuthenticationStateProvider
	{
		private bool _isAuthenticated = isAuthenticated;

		public void Set(bool isAuthenticated)
		{
			_isAuthenticated = isAuthenticated;
			NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
		}

		public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
			Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
				new ClaimsIdentity(_isAuthenticated ? "test" : null))));
	}

	private sealed class StubNavigationManager : NavigationManager
	{
		public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/apps");

		public bool Reloaded { get; private set; }

		public override void Refresh(bool forceReload = false) => Reloaded = forceReload;
	}
}
