using System.Net;
using System.Text;
using Amazon.IdentityManagement;
using Amazon.Runtime;
using Microsoft.Extensions.Configuration;
using S3EnvManager.Sops;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

/// <summary>AWS SDK v4가 빈 목록을 null로 돌려주는 동작은 fake로는 드러나지 않아, 실제 SDK에 가짜 HTTP
/// 응답을 물려 검증한다.</summary>
public class IamAccessKeyListTests
{
	[Fact]
	public async Task DeleteUserAsync_DeletesUser_WhenItHasNoAccessKeys()
	{
		var handler = new StubIamHandler();
		using var iam = CreateClient(handler);

		await new IamAppCredentialProvisioner(iam).DeleteUserAsync("app");

		Assert.Equal(["ListAccessKeys", "DeleteUserPolicy", "DeleteUser"], handler.Actions);
	}

	[Fact]
	public async Task ListAccessKeyIdsAsync_ReturnsEmpty_WhenUserHasNoAccessKeys()
	{
		using var iam = CreateClient(new StubIamHandler());
		var provisioner = new AwsBootstrapAppIdentityProvisioner(
			iam, new EmptyCredentialStore(), new ConfigurationBuilder().Build());

		Assert.Empty(await provisioner.ListAccessKeyIdsAsync());
	}

	private static AmazonIdentityManagementServiceClient CreateClient(StubIamHandler handler) =>
		new(
			new BasicAWSCredentials("test", "test"),
			new AmazonIdentityManagementServiceConfig
			{
				ServiceURL = "https://iam.test.local",
				AuthenticationRegion = "us-east-1",
				MaxErrorRetry = 0,
				HttpClientFactory = new StubHttpClientFactory(handler),
			});

	private sealed class EmptyCredentialStore : IAwsBootstrapCredentialStore
	{
		public Task SaveAsync(
			CmkRole role, string accessKeyId, string secretAccessKey,
			CancellationToken cancellationToken = default) => throw new NotSupportedException();

		public Task<BootstrapCredentialLookup> GetAsync(
			CmkRole role, CancellationToken cancellationToken = default) =>
			Task.FromResult(BootstrapCredentialLookup.NotConfigured);

		public Task ClearAsync(CmkRole role, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();
	}

	private sealed class StubHttpClientFactory(HttpMessageHandler handler) : HttpClientFactory
	{
		public override HttpClient CreateHttpClient(IClientConfig clientConfig) =>
			new(handler, disposeHandler: false);

		public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
	}

	private sealed class StubIamHandler : HttpMessageHandler
	{
		public List<string> Actions { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var body = await request.Content!.ReadAsStringAsync(cancellationToken);
			var action = body.Split('&').Single(p => p.StartsWith("Action=", StringComparison.Ordinal))[7..];
			Actions.Add(action);
			var result = action == "ListAccessKeys"
				? "<ListAccessKeysResult><AccessKeyMetadata/><IsTruncated>false</IsTruncated>" +
					"</ListAccessKeysResult>"
				: "";
			var xml = $"<{action}Response xmlns=\"https://iam.amazonaws.com/doc/2010-05-08/\">{result}" +
				$"<ResponseMetadata><RequestId>x</RequestId></ResponseMetadata></{action}Response>";
			return new HttpResponseMessage(HttpStatusCode.OK)
			{
				RequestMessage = request,
				Content = new StringContent(xml, Encoding.UTF8, "text/xml"),
			};
		}
	}
}
