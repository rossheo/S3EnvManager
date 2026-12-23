using S3EnvManager.Sops;

namespace S3EnvManager.Web.Services;

/// <summary>시크릿 편집 화면의 한 행 - 키=값이거나 주석이다.</summary>
public sealed class SecretEditRow
{
	public bool IsComment { get; set; }
	public string Key { get; set; } = string.Empty;
	public string Value { get; set; } = string.Empty;
	public DateTime? ExpiresAt { get; set; }
	public Guid? SharedSecretReferenceId { get; set; }

	/// <summary>값이나 만료일이 저장본과 다른 키의 수. 참조 키의 만료일은 공유 시크릿이 관리하므로
	/// 비교하지 않는다.</summary>
	public static Int32 CountChangedKeys(
		IEnumerable<SecretEditRow> rows,
		IReadOnlyDictionary<string, string> baseValues,
		IReadOnlyDictionary<string, DateTime?> baseExpirations)
	{
		// 키 중복 시 ToDictionary는 예외를 던지므로(편집 중 일시적으로 겹칠 수 있음), 여기서는
		// 마지막 행으로 덮어써 렌더가 죽지 않게만 한다 - 중복 검증은 "저장" 시 따로 한다.
		var current = new Dictionary<string, SecretEditRow>();
		foreach (var row in rows.Where(r => r.Key.Length > 0))
		{
			current[row.Key] = row;
		}

		return current.Keys.Union(baseValues.Keys).Count(key =>
			!current.TryGetValue(key, out var row) ||
			!baseValues.TryGetValue(key, out var baseValue) ||
			row.Value != baseValue ||
			(!row.SharedSecretReferenceId.HasValue &&
				row.ExpiresAt?.Date != baseExpirations.GetValueOrDefault(key)));
	}

	/// <summary>고급 편집 텍스트를 현재 행에 반영한 새 행 목록을 만든다. 텍스트는 만료일과 공유 시크릿
	/// 참조를 담지 못하므로 같은 이름의 기존 행에서 이어받는다.</summary>
	public static List<SecretEditRow> ApplyText(
		IReadOnlyList<SecretEditRow> currentRows, IEnumerable<SopsDotEnvLine> lines)
	{
		// 참조 키(공유 시크릿)는 고급 편집 대상이 아니므로 그대로 보존한다. 텍스트에 참조 키와
		// 같은 이름이 들어와도 참조가 우선이다(값은 무시하고 그 자리에 참조 행을 둔다). 텍스트에서
		// 지워진 참조 키는 맨 앞에 남긴다.
		// 표에서 키를 같은 이름으로 바꿔 둔 상태일 수 있어 ToDictionary 대신 TryAdd로 모은다(첫 참조
		// 행이 텍스트 위치를 차지하고, 나머지는 텍스트에 없는 참조 행처럼 맨 앞에 남는다).
		var referenceRowsByKey = new Dictionary<string, SecretEditRow>();
		var expirationsByKey = new Dictionary<string, DateTime?>();
		var leadingRows = new List<SecretEditRow>();
		foreach (var row in currentRows.Where(r => !r.IsComment))
		{
			if (!row.SharedSecretReferenceId.HasValue)
			{
				expirationsByKey.TryAdd(row.Key, row.ExpiresAt);
			}
			else if (!referenceRowsByKey.TryAdd(row.Key, row))
			{
				leadingRows.Add(row);
			}
		}

		var textRows = new List<SecretEditRow>();
		foreach (var line in lines)
		{
			if (line.IsComment)
			{
				textRows.Add(new SecretEditRow { IsComment = true, Value = line.Value });
			}
			else if (referenceRowsByKey.Remove(line.Key!, out var referenceRow))
			{
				textRows.Add(referenceRow);
			}
			else
			{
				textRows.Add(new SecretEditRow
				{
					Key = line.Key!,
					Value = line.Value,
					ExpiresAt = expirationsByKey.GetValueOrDefault(line.Key!),
				});
			}
		}

		return [.. leadingRows, .. referenceRowsByKey.Values, .. textRows];
	}
}
