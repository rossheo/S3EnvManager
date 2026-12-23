namespace S3EnvManager.Web.Services;

// base 번들(`{app}/{env}.env`, 1단)과 overwrite 번들(`{app}/{env}.overwrite.env`, 3단 최종
// 강제 override). 로컬 env var(2단)는 S3EnvManager가 관여하지 않는다.
public enum SecretBundleKind
{
	Base,
	Overwrite,
}

public interface ISecretBundleService
{
	Task<SecretEditSession> LoadForEditAsync(
		Guid envId, SecretBundleKind kind = SecretBundleKind.Base,
		CancellationToken cancellationToken = default);

	// 저장 성공 시 감사 로그에는 어떤 키가 추가/변경/삭제됐는지만 남기고 값 자체는 남기지 않는다.
	// editedReferences(키 이름 -> SharedSecretId)는 호출자(ISharedSecretReferenceService)가 이미
	// 그랜트 검증과 값 resolve를 마친 뒤 넘긴다 - 여기서는 SharedSecretReference 행을
	// KeyExpiration과 동일한 방식으로 같은 트랜잭션 안에서 upsert/delete만 한다(S3 PUT과 참조
	// 행 기록이 분리되면 크래시로 dangling이 생길 수 있어 반드시 같은 트랜잭션이어야 한다).
	// editedExpirations도 부분 맵이다 - 담긴 키만 적용하고(값이 null이면 만료일 제거), 언급되지 않은
	// 키의 기존 만료일은 유지한다. null을 넘기면 만료일을 바꾸지 않는다.
	// editedComments가 null이면 주석 없이 저장한다 - 기존 주석을 유지하려는 호출자는
	// LoadForEditAsync가 준 Comments를 baseComments/editedComments로 그대로 넘겨야 한다.
	Task<SaveOutcome> SaveAsync(
		Guid envId,
		IReadOnlyDictionary<string, string> baseSnapshot,
		string? baseETag,
		IReadOnlyDictionary<string, string> editedValues,
		string? actorUserId = null,
		string? actorEmail = null,
		SecretBundleKind kind = SecretBundleKind.Base,
		IReadOnlyDictionary<string, DateTimeOffset?>? editedExpirations = null,
		IReadOnlyDictionary<string, Guid>? editedReferences = null,
		IReadOnlyList<SecretComment>? baseComments = null,
		IReadOnlyList<SecretComment>? editedComments = null,
		CancellationToken cancellationToken = default);

	// 값은 복호화하지 않으므로, 오래된 버전을 감쌌던 CMK가 제거되어 있어도 실패하지 않는다.
	Task<IReadOnlyList<SecretObjectVersion>> ListHistoryAsync(
		Guid envId, SecretBundleKind kind = SecretBundleKind.Base,
		CancellationToken cancellationToken = default);

	// 그 버전이 이미 제거된 CMK로 감싸져 있으면 KMS 호출이 실패한다 - 호출자가 잡아서 안내해야 한다.
	Task<IReadOnlyDictionary<string, string>> LoadVersionAsync(
		Guid envId, string versionId, SecretBundleKind kind = SecretBundleKind.Base,
		CancellationToken cancellationToken = default);
}
