using MudBlazor;

namespace S3EnvManager.Web.Components.Shared;

public static class ConfirmDialogExtensions
{
	// 바깥 클릭/Esc/취소는 모두 "하지 않음"이다.
	public static async Task<bool> ConfirmAsync(
		this IDialogService dialogService, string title, string message, string confirmText,
		bool destructive = false)
	{
		var parameters = new DialogParameters<ConfirmDialog>
		{
			{ x => x.Message, message },
			{ x => x.ConfirmText, confirmText },
			{ x => x.Destructive, destructive },
		};
		var dialog = await dialogService.ShowAsync<ConfirmDialog>(title, parameters, AppDialogOptions.Small);
		var result = await dialog.Result;
		return result is { Canceled: false };
	}
}
