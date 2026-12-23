using System.Text;

namespace S3EnvManager.Web.Services;

public sealed class DiscordNotifier(
	HttpClient httpClient, ILogger<DiscordNotifier> logger) : IDiscordNotifier
{
	// 넘으면 Discord가 400으로 거부해 메시지 전체가 사라진다.
	private const Int32 MaxContentLength = 2000;

	public async Task SendAsync(
		string webhookUrl, string content, CancellationToken cancellationToken = default)
	{
		foreach (var part in SplitContent(content))
		{
			await SendPartAsync(webhookUrl, part, cancellationToken).ConfigureAwait(false);
		}
	}

	private static List<string> SplitContent(string content)
	{
		var parts = new List<string>();
		var current = new StringBuilder();
		foreach (var line in content.Split('\n'))
		{
			var rest = line;
			if (current.Length > 0 && current.Length + 1 + rest.Length > MaxContentLength)
			{
				parts.Add(current.ToString());
				current.Clear();
			}
			while (rest.Length > MaxContentLength)
			{
				// 서로게이트 쌍 가운데를 자르지 않는다.
				var cut = Char.IsHighSurrogate(rest[MaxContentLength - 1])
					? MaxContentLength - 1
					: MaxContentLength;
				parts.Add(rest[..cut]);
				rest = rest[cut..];
			}
			if (current.Length > 0)
			{
				current.Append('\n');
			}
			current.Append(rest);
		}
		if (current.Length > 0)
		{
			parts.Add(current.ToString());
		}
		return parts;
	}

	private async Task SendPartAsync(string webhookUrl, string content, CancellationToken cancellationToken)
	{
		try
		{
			var response = await httpClient.PostAsJsonAsync(webhookUrl, new { content }, cancellationToken)
				.ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				logger.LogWarning(
					"Discord 웹훅 발송 실패: {StatusCode}", response.StatusCode);
			}
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Discord 웹훅 발송 중 예외가 발생했습니다.");
		}
	}
}
