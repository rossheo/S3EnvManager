using Microsoft.AspNetCore.Identity;

namespace S3EnvManager.Web.Components.Account;

// 가입/비밀번호 변경 화면은 IdentityError.Description을 그대로 보여주므로 화면 언어에 맞춘다.
internal sealed class KoreanIdentityErrorDescriber : IdentityErrorDescriber
{
	public override IdentityError DefaultError() =>
		Create(nameof(DefaultError), "알 수 없는 오류가 발생했습니다.");

	public override IdentityError ConcurrencyFailure() =>
		Create(nameof(ConcurrencyFailure), "다른 곳에서 먼저 변경되었습니다. 새로고침한 뒤 다시 시도하세요.");

	public override IdentityError PasswordMismatch() =>
		Create(nameof(PasswordMismatch), "현재 비밀번호가 올바르지 않습니다.");

	public override IdentityError InvalidToken() =>
		Create(nameof(InvalidToken), "링크나 코드가 올바르지 않거나 만료되었습니다.");

	public override IdentityError RecoveryCodeRedemptionFailed() =>
		Create(nameof(RecoveryCodeRedemptionFailed), "복구 코드를 사용하지 못했습니다.");

	public override IdentityError LoginAlreadyAssociated() =>
		Create(nameof(LoginAlreadyAssociated), "이 외부 로그인은 이미 다른 계정에 연결되어 있습니다.");

	public override IdentityError InvalidUserName(string? userName) =>
		Create(nameof(InvalidUserName), $"사용자 이름 '{userName}'에 쓸 수 없는 문자가 있습니다.");

	public override IdentityError InvalidEmail(string? email) =>
		Create(nameof(InvalidEmail), $"이메일 '{email}'이(가) 올바르지 않습니다.");

	public override IdentityError DuplicateUserName(string userName) =>
		Create(nameof(DuplicateUserName), $"'{userName}'은(는) 이미 사용 중입니다.");

	public override IdentityError DuplicateEmail(string email) =>
		Create(nameof(DuplicateEmail), $"이메일 '{email}'은(는) 이미 사용 중입니다.");

	public override IdentityError InvalidRoleName(string? role) =>
		Create(nameof(InvalidRoleName), $"역할 이름 '{role}'이(가) 올바르지 않습니다.");

	public override IdentityError DuplicateRoleName(string role) =>
		Create(nameof(DuplicateRoleName), $"역할 이름 '{role}'은(는) 이미 사용 중입니다.");

	public override IdentityError UserAlreadyHasPassword() =>
		Create(nameof(UserAlreadyHasPassword), "이미 비밀번호가 설정되어 있습니다.");

	public override IdentityError UserLockoutNotEnabled() =>
		Create(nameof(UserLockoutNotEnabled), "이 사용자는 잠금을 쓸 수 없습니다.");

	public override IdentityError UserAlreadyInRole(string role) =>
		Create(nameof(UserAlreadyInRole), $"이미 '{role}' 역할을 가지고 있습니다.");

	public override IdentityError UserNotInRole(string role) =>
		Create(nameof(UserNotInRole), $"'{role}' 역할을 가지고 있지 않습니다.");

	public override IdentityError PasswordTooShort(Int32 length) =>
		Create(nameof(PasswordTooShort), $"비밀번호는 {length}자 이상이어야 합니다.");

	public override IdentityError PasswordRequiresUniqueChars(Int32 uniqueChars) =>
		Create(nameof(PasswordRequiresUniqueChars),
			$"비밀번호에 서로 다른 문자가 {uniqueChars}개 이상 있어야 합니다.");

	public override IdentityError PasswordRequiresNonAlphanumeric() =>
		Create(nameof(PasswordRequiresNonAlphanumeric), "비밀번호에 특수문자가 하나 이상 있어야 합니다.");

	public override IdentityError PasswordRequiresDigit() =>
		Create(nameof(PasswordRequiresDigit), "비밀번호에 숫자가 하나 이상 있어야 합니다.");

	public override IdentityError PasswordRequiresLower() =>
		Create(nameof(PasswordRequiresLower), "비밀번호에 영문 소문자가 하나 이상 있어야 합니다.");

	public override IdentityError PasswordRequiresUpper() =>
		Create(nameof(PasswordRequiresUpper), "비밀번호에 영문 대문자가 하나 이상 있어야 합니다.");

	private static IdentityError Create(string code, string description) =>
		new() { Code = code, Description = description };
}
