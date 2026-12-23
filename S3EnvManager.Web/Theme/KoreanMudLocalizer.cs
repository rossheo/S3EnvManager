using Microsoft.Extensions.Localization;
using MudBlazor;

namespace S3EnvManager.Web.Theme;

// MudBlazor가 스스로 붙이는 문구(스크린 리더용 버튼 이름, 입력 오류)를 화면 언어에 맞춘다.
// 이 앱이 쓰지 않는 컴포넌트의 키는 옮기지 않았으며, 그런 키는 기본 영어로 표시된다.
internal sealed class KoreanMudLocalizer : MudLocalizer
{
	private static readonly Dictionary<string, string> Texts = new()
	{
		["Converter_InvalidDateTime"] = "올바른 날짜가 아닙니다.",
		["Converter_InvalidNumber"] = "올바른 숫자가 아닙니다.",
		["MudAlert_Close"] = "닫기",
		["MudBaseDatePicker_NextMonth"] = "다음 달 {0}",
		["MudBaseDatePicker_NextYear"] = "다음 해 {0}",
		["MudBaseDatePicker_Open"] = "달력 열기",
		["MudBaseDatePicker_PrevMonth"] = "이전 달 {0}",
		["MudBaseDatePicker_PrevYear"] = "이전 해 {0}",
		["MudBreadcrumbs_Label"] = "현재 위치",
		["MudChip_Close"] = "닫기",
		["MudDialog_Close"] = "닫기",
		["MudFormComponent_Required"] = "필수 항목입니다.",
		["MudInput_Clear"] = "지우기",
		["MudInput_Decrement"] = "감소",
		["MudInput_Increment"] = "증가",
		["MudNavGroup_ToggleExpand"] = "{0} 펼치기/접기",
		["MudSnackbar_Close"] = "알림 닫기",
		["MudTablePager_FirstPage"] = "첫 페이지",
		["MudTablePager_LastPage"] = "마지막 페이지",
		["MudTablePager_NextPage"] = "다음 페이지",
		["MudTablePager_PreviousPage"] = "이전 페이지",
		["MudTable_Loading"] = "불러오는 중입니다...",
	};

	public override LocalizedString this[string key] =>
		Texts.TryGetValue(key, out var text)
			? new LocalizedString(key, text)
			: new LocalizedString(key, key, resourceNotFound: true);
}
