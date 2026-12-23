using S3EnvManager.Sops;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

public class SecretEditRowTests
{
	[Fact]
	public void ApplyText_CarriesOverExpiration_ByKeyName()
	{
		var expiresAt = new DateTime(2030, 1, 1);
		List<SecretEditRow> current =
		[
			new() { Key = "KEEP", Value = "1", ExpiresAt = expiresAt },
			new() { Key = "GONE", Value = "2", ExpiresAt = expiresAt },
		];

		var rows = SecretEditRow.ApplyText(
			current, [SopsDotEnvLine.Entry("KEEP", "changed"), SopsDotEnvLine.Entry("NEW", "3")]);

		Assert.Equal(["KEEP", "NEW"], rows.Select(r => r.Key));
		Assert.Equal("changed", rows[0].Value);
		Assert.Equal(expiresAt, rows[0].ExpiresAt);
		Assert.Null(rows[1].ExpiresAt);
	}

	[Fact]
	public void ApplyText_KeepsReferenceRowsAndComments()
	{
		var inText = new SecretEditRow { Key = "REF", SharedSecretReferenceId = Guid.NewGuid() };
		var duplicate = new SecretEditRow { Key = "REF", SharedSecretReferenceId = Guid.NewGuid() };
		var notInText = new SecretEditRow { Key = "REF2", SharedSecretReferenceId = Guid.NewGuid() };

		var rows = SecretEditRow.ApplyText(
			[inText, duplicate, notInText],
			[SopsDotEnvLine.Comment(" 주석"), SopsDotEnvLine.Entry("REF", "ignored")]);

		Assert.Equal(4, rows.Count);
		Assert.Same(duplicate, rows[0]);
		Assert.Same(notInText, rows[1]);
		Assert.True(rows[2].IsComment);
		Assert.Same(inText, rows[3]);
	}

	private static readonly DateTime Expiry = new(2031, 1, 1);

	[Fact]
	public void CountChangedKeys_CountsValueAndExpirationChanges_OncePerKey()
	{
		var baseValues = new Dictionary<string, string>
		{
			["SAME"] = "1", ["EXPIRY"] = "1", ["CLEARED"] = "1", ["BOTH"] = "1", ["DELETED"] = "1",
		};
		var baseExpirations = new Dictionary<string, DateTime?> { ["SAME"] = Expiry, ["CLEARED"] = Expiry };
		SecretEditRow[] rows =
		[
			new() { Key = "SAME", Value = "1", ExpiresAt = Expiry },
			new() { Key = "EXPIRY", Value = "1", ExpiresAt = Expiry },
			new() { Key = "CLEARED", Value = "1" },
			new() { Key = "BOTH", Value = "2", ExpiresAt = Expiry },
			new() { Key = "ADDED", Value = "1" },
			new() { IsComment = true, Value = "주석" },
			new(),
		];

		Assert.Equal(5, SecretEditRow.CountChangedKeys(rows, baseValues, baseExpirations));
	}

	[Fact]
	public void CountChangedKeys_IgnoresReferenceExpiration_AndToleratesDuplicateKeys()
	{
		var baseValues = new Dictionary<string, string> { ["SHARED"] = "1", ["DUP"] = "2" };
		SecretEditRow[] rows =
		[
			new()
			{
				Key = "SHARED", Value = "1", ExpiresAt = Expiry, SharedSecretReferenceId = Guid.NewGuid(),
			},
			new() { Key = "DUP", Value = "1" },
			new() { Key = "DUP", Value = "2" },
		];

		var changed = SecretEditRow.CountChangedKeys(rows, baseValues, new Dictionary<string, DateTime?>());
		Assert.Equal(0, changed);
	}
}
