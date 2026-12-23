using System.Reflection;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

public class AuditEventLabelsTests
{
	public static TheoryData<string> AllEventTypes()
	{
		var data = new TheoryData<string>();
		foreach (var field in typeof(AuditEventTypes).GetFields(BindingFlags.Public | BindingFlags.Static))
		{
			if (field.IsLiteral && field.GetRawConstantValue() is string eventType)
			{
				data.Add(eventType);
			}
		}

		return data;
	}

	[Theory]
	[MemberData(nameof(AllEventTypes))]
	public void Get_HasLabelForEveryEventType(string eventType)
	{
		Assert.NotEqual(eventType, AuditEventLabels.Get(eventType));
	}

	[Fact]
	public void Get_ReturnsOriginalValue_WhenEventTypeIsUnknown()
	{
		Assert.Equal("LegacyEvent", AuditEventLabels.Get("LegacyEvent"));
	}
}
