namespace S3EnvManager.Web.Services;

public sealed record StoredSecretObject(string Content, string ETag, string? VersionId);

public sealed record PutSecretObjectResult(string ETag, string? VersionId);

// ActorEmail은 CMK 재래핑 등 시스템 작업이 쓴 버전이거나 이 기능 추가 이전 버전은 null.
public sealed record SecretObjectVersion(
	string VersionId, bool IsLatest, DateTimeOffset LastModified, string ETag, string? ActorEmail = null);

/// <summary>조건부 쓰기의 전제(쓰는 쪽이 마지막으로 본 ETag)가 깨졌다 - 그사이 다른 쓰기가 있었다.</summary>
public sealed class SecretObjectChangedException(Exception? innerException = null)
	: Exception("저장하는 사이 S3의 오브젝트가 변경되었습니다. 다시 시도해 주세요.", innerException);

public interface ISecretObjectStore
{
	Task<StoredSecretObject?> GetCurrentAsync(
		string bucket, string key, CancellationToken cancellationToken = default);

	// expectedETag는 덮어쓸 현재 오브젝트의 ETag이고, null이면 오브젝트가 아직 없어야 한다. 어긋나면
	// 아무것도 쓰지 않고 SecretObjectChangedException을 던진다.
	Task<PutSecretObjectResult> PutAsync(
		string bucket, string key, string content, string? expectedETag, string? actorEmail = null,
		CancellationToken cancellationToken = default);

	// 저장 검증 실패 시 직전 버전을 현재 버전 위에 그대로 복원한다(재암호화 없이 CopyObject) - 지금
	// 유일한 호출자(SecretBundleService.SaveAsync)는 같은 요청 안에서 방금 전 버전으로만 되돌리므로
	// CMK 회전이 끼어들 수 없어 안전하다. 나중에 "임의의 과거 버전으로 롤백" 기능을 추가한다면,
	// versionId가 감싼 CMK가 그사이 레지스트리에서 제거/삭제됐을 수 있다는 걸 고려해야 한다 - 바이트를
	// 그대로 복사하면 그 옛 CMK 참조가 그대로 현재 버전이 되어, admin 엔트리로 값을 복호화한 뒤 현재
	// 활성 CMK로 재래핑(재저장)하는 것과는 다른 함정에 빠질 수 있다.
	Task RestoreVersionAsync(
		string bucket, string key, string versionId, CancellationToken cancellationToken = default);

	// 직전 버전이 없을 때(최초 저장 검증 실패)의 폴백 - 방금 쓴 손상된 오브젝트를 지운다.
	Task DeleteAsync(string bucket, string key, CancellationToken cancellationToken = default);

	// S3 버전은 불변이라 noncurrent 버전의 admin 엔트리는 제자리 재래핑이 불가능하다 - CMK
	// 제거 시 그 버전을 참조하는 버전 자체를 지우는 수밖에 없다. includeActorEmail은 버전마다
	// HEAD 요청이 추가되므로 저장 히스토리 화면에서만 켠다.
	//
	// 두 호출자가 정반대를 원한다: CMK 제거는 maxVersions를 null로 두고 전수 열거해야 한다
	// (하나라도 빠뜨리면 제거된 CMK로 감싼 버전이 영영 복호화 불가능해진다). 반면 히스토리
	// 화면은 상한을 준다 - 버전마다 HEAD가 붙는 데다 화면이 전 행을 한 번에 렌더링한다.
	Task<List<SecretObjectVersion>> ListVersionsAsync(
		string bucket, string key, bool includeActorEmail = false, Int32? maxVersions = null,
		CancellationToken cancellationToken = default);

	Task<string> GetVersionContentAsync(
		string bucket, string key, string versionId, CancellationToken cancellationToken = default);

	// 파괴적 작업 - 그 버전으로의 롤백이 다시는 불가능해진다. 현재 버전을 넘기면 안 된다(호출자 책임).
	Task DeleteVersionAsync(
		string bucket, string key, string versionId, CancellationToken cancellationToken = default);
}