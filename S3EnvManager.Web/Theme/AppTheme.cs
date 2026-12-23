using MudBlazor;

namespace S3EnvManager.Web.Theme;

// 전체 화면에 일괄 적용되는 사내 운영 도구용 MudBlazor 테마. 레이아웃이 정적으로 렌더되어 서버에서는
// 사용자의 테마 선택을 알 수 없으므로, 밝은/어두운 팔레트를 서로 다른 CSS 범위로 함께 내려보내고
// wwwroot/js/theme.js가 <html data-theme>로 하나를 고른다.
public static class AppTheme
{
	public static readonly MudTheme Light = Create(":root");
	public static readonly MudTheme Dark = Create(":root[data-theme=dark]");

	private static MudTheme Create(string scope) => new()
	{
		PseudoCss = new PseudoCss { Scope = scope },
		PaletteLight = new PaletteLight
		{
			Primary = "#3B5BDB",
			Secondary = "#57606A",
			Tertiary = "#0B7285",
			AppbarBackground = "#FFFFFF",
			AppbarText = "#1F2328",
			Background = "#F6F7F9",
			BackgroundGray = "#F1F3F5",
			Surface = "#FFFFFF",
			DrawerBackground = "#FFFFFF",
			DrawerText = "#1F2328",
			DrawerIcon = "#57606A",
			TextPrimary = "#1F2328",
			TextSecondary = "#57606A",
			ActionDefault = "#57606A",
			Divider = "#E4E7EB",
			DividerLight = "#EDEFF2",
			LinesDefault = "#E4E7EB",
			LinesInputs = "#868E96",
			TableLines = "#EAECEF",
			TableHover = "#F1F3F5",
			Success = "#2E7D32",
			Warning = "#B54708",
			Error = "#C62828",
			Info = "#0B6BCB",
		},
		PaletteDark = new PaletteDark
		{
			Primary = "#91A7FF",
			PrimaryContrastText = "#10131A",
			Secondary = "#AEB6C2",
			SecondaryContrastText = "#10131A",
			Tertiary = "#66D9E8",
			TertiaryContrastText = "#10131A",
			Black = "#10131A",
			AppbarBackground = "#181C24",
			AppbarText = "#E6E9EF",
			Background = "#10131A",
			BackgroundGray = "#1E232D",
			Surface = "#181C24",
			DrawerBackground = "#181C24",
			DrawerText = "#E6E9EF",
			DrawerIcon = "#AEB6C2",
			TextPrimary = "#E6E9EF",
			TextSecondary = "#AEB6C2",
			TextDisabled = "#7D8694",
			ActionDefault = "#AEB6C2",
			ActionDisabled = "#7D8694",
			ActionDisabledBackground = "#2A303C",
			Divider = "#2D3340",
			DividerLight = "#252A35",
			LinesDefault = "#2D3340",
			LinesInputs = "#6B7484",
			TableLines = "#2D3340",
			TableHover = "#212632",
			Success = "#69DB7C",
			SuccessContrastText = "#10131A",
			Warning = "#FFC078",
			WarningContrastText = "#10131A",
			Error = "#FF8787",
			ErrorContrastText = "#10131A",
			Info = "#74C0FC",
			InfoContrastText = "#10131A",
		},
		Typography = new Typography
		{
			Default = new DefaultTypography
			{
				FontFamily =
				[
					"-apple-system", "Segoe UI", "Malgun Gothic", "Apple SD Gothic Neo",
					"Noto Sans KR", "sans-serif",
				],
				FontSize = "0.875rem",
			},
			H3 = new H3Typography { FontSize = "1.75rem", FontWeight = "700" },
			H4 = new H4Typography { FontSize = "1.5rem", FontWeight = "700", LineHeight = "1.3" },
			H5 = new H5Typography { FontSize = "1.25rem", FontWeight = "600" },
			H6 = new H6Typography { FontSize = "1.0625rem", FontWeight = "600" },
			Button = new ButtonTypography { TextTransform = "none", FontWeight = "600" },
		},
		LayoutProperties = new LayoutProperties
		{
			DefaultBorderRadius = "10px",
		},
	};
}
