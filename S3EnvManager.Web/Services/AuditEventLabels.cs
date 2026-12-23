namespace S3EnvManager.Web.Services;

// 감사 로그 화면에 보일 이름만 담당한다 - DB에는 AuditEventTypes 값을 그대로 저장한다.
public static class AuditEventLabels
{
	private static readonly Dictionary<string, string> Labels = new()
	{
		[AuditEventTypes.SecretEdited] = "시크릿 편집",
		[AuditEventTypes.OverwriteSecretEdited] = "overwrite 시크릿 편집",
		[AuditEventTypes.AppRegistered] = "App 등록",
		[AuditEventTypes.AppDeleted] = "App 삭제",
		[AuditEventTypes.AppPurged] = "App 영구 삭제",
		[AuditEventTypes.UserRoleChanged] = "사용자 역할 변경",
		[AuditEventTypes.UserLockoutChanged] = "계정 잠금 변경",
		[AuditEventTypes.CredentialIssued] = "자격증명 발급",
		[AuditEventTypes.CredentialRevealed] = "자격증명 조회",
		[AuditEventTypes.CredentialRevoked] = "자격증명 폐기",
		[AuditEventTypes.BucketSelfHealed] = "버킷 자가 치유",
		[AuditEventTypes.CmkRegistered] = "CMK 등록",
		[AuditEventTypes.CmkPromoted] = "CMK 승격",
		[AuditEventTypes.CmkRemoved] = "CMK 제거",
		[AuditEventTypes.DataKeyRotated] = "데이터 키 로테이션",
		[AuditEventTypes.DataKeyRotationIntervalChanged] = "데이터 키 로테이션 주기 변경",
		[AuditEventTypes.DecryptCacheCleared] = "Decrypt 캐시 비우기",
		[AuditEventTypes.DbBackupAccountRotated] = "DB 백업 계정 재발급",
		[AuditEventTypes.DbBackupAccountPasswordRevealed] = "DB 백업 계정 비밀번호 조회",
		[AuditEventTypes.FeatureSwitchChanged] = "Feature 스위치 변경",
		[AuditEventTypes.AutoProvisioningRun] = "자동 프로비저닝 실행",
		[AuditEventTypes.DataProtectionCertificateRotated] = "Data Protection 인증서 로테이션",
		[AuditEventTypes.SharedSecretCreated] = "공유 시크릿 등록",
		[AuditEventTypes.SharedSecretUpdated] = "공유 시크릿 수정",
		[AuditEventTypes.SharedSecretDeleted] = "공유 시크릿 삭제",
		[AuditEventTypes.SharedSecretGrantAdded] = "공유 시크릿 참조 허가",
		[AuditEventTypes.SharedSecretGrantRevoked] = "공유 시크릿 참조 허가 해제",
		[AuditEventTypes.SharedSecretReferenceAttached] = "공유 시크릿 참조 연결",
		[AuditEventTypes.SharedSecretReferenceDetached] = "공유 시크릿 참조 해제",
		[AuditEventTypes.SharedSecretCascadeMaterialized] = "공유 시크릿 값 전파",
	};

	// 이름을 등록하지 않은(예전 버전이 남긴) 이벤트는 원래 값을 그대로 보여준다.
	public static string Get(string eventType) => Labels.GetValueOrDefault(eventType, eventType);
}
