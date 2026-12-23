using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

public class DiscordNotifierTests
{
	private const string WebhookUrl = "https://discord.com/api/webhooks/1/token";

	[Fact]
	public async Task SendAsync_SplitsLongContentByLine_WithoutLosingAnything()
	{
		var content = string.Join(
			'\n', Enumerable.Range(0, 200).Select(i => $"- app/dev KEY_{i}: 2030-01-01"));

		var sent = await SendAsync(content);

		Assert.True(sent.Count > 1);
		Assert.All(sent, part => Assert.InRange(part.Length, 1, 2000));
		Assert.Equal(content, string.Join('\n', sent));
	}

	[Fact]
	public async Task SendAsync_SendsShortContentOnce()
	{
		Assert.Equal(["a\nb"], await SendAsync("a\nb"));
	}

	[Fact]
	public async Task SendAsync_CutsSingleOverlongLine_WithoutBreakingSurrogatePairs()
	{
		var content = new string('a', 1999) + "😀" + new string('b', 2500);

		var sent = await SendAsync(content);

		Assert.All(sent, part => Assert.InRange(part.Length, 1, 2000));
		Assert.Equal(content, string.Concat(sent));
	}

	private static async Task<List<string>> SendAsync(string content)
	{
		var handler = new RecordingHandler();
		using var httpClient = new HttpClient(handler);
		await new DiscordNotifier(httpClient, NullLogger<DiscordNotifier>.Instance)
			.SendAsync(WebhookUrl, content);
		return handler.Contents;
	}

	private sealed class RecordingHandler : HttpMessageHandler
	{
		public List<string> Contents { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
			Contents.Add(body.GetProperty("content").GetString()!);
			return new HttpResponseMessage(HttpStatusCode.NoContent);
		}
	}
}
