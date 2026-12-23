using MudBlazor;

namespace S3EnvManager.Web.Components.Shared;

// 대화상자가 내용의 min-width에 기대면 좁은 화면을 넘치므로, 폭은 항상 여기서 고른다.
public static class AppDialogOptions
{
	public static readonly DialogOptions Small = Create(MaxWidth.Small);
	public static readonly DialogOptions Medium = Create(MaxWidth.Medium);
	public static readonly DialogOptions Large = Create(MaxWidth.Large);

	// 입력을 받는 대화상자는 Esc나 바깥 클릭 한 번에 입력하던 내용을 잃지 않도록 취소/닫기 버튼으로만 닫는다.
	public static readonly DialogOptions SmallForm = Create(MaxWidth.Small, dismissible: false);
	public static readonly DialogOptions MediumForm = Create(MaxWidth.Medium, dismissible: false);

	private static DialogOptions Create(MaxWidth maxWidth, bool dismissible = true) => new()
	{
		MaxWidth = maxWidth,
		FullWidth = true,
		CloseButton = true,
		CloseOnEscapeKey = dismissible,
		BackdropClick = dismissible,
	};
}
