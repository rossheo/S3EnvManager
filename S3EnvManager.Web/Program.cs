using Amazon.IdentityManagement;
using Amazon.KeyManagementService;
using Amazon.SecurityToken;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MudBlazor;
using MudBlazor.Services;
using S3EnvManager.Database;
using S3EnvManager.Sops;
using S3EnvManager.Web.Components;
using S3EnvManager.Web.Components.Account;
using S3EnvManager.Web.Services;
using S3EnvManager.Web.Theme;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddMudServices();
builder.Services.AddTransient<MudLocalizer, KoreanMudLocalizer>();
// 화면은 한국어뿐이므로 브라우저 언어가 영어여도 한국어 문구를 쓴다.
builder.Services.AddLocalizationInterceptor(services => new DefaultLocalizationInterceptor(
	services.GetRequiredService<ILoggerFactory>(), services.GetRequiredService<MudLocalizer>())
{
	IgnoreDefaultEnglish = true,
});

builder.Services.AddRazorComponents()
	.AddInteractiveServerComponents();

builder.Services.AddMemoryCache();
builder.Services.TryAddSingleton(TimeProvider.System);

// KMS 호출량 계측 - free tier 한도에 얼마나 근접했는지를 AWS 콘솔 밖에서 보기 위함.
builder.Services.AddMetrics();
builder.Services.AddSingleton<KmsMetrics>();
builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(KmsMetrics.MeterName));

// Decrypt 캐시는 공유 IMemoryCache가 아니라 전용 인스턴스를 쓴다 - SizeLimit이 걸린 캐시는
// 모든 Set이 Size를 지정해야 해서, 공유 캐시에 걸면 그것을 쓰는 다른 코드(프레임워크 포함)의
// Set이 전부 깨진다.
// 구체 타입(MemoryCache)으로도 같은 키에 등록해둔다 - DecryptCacheAdmin이 Clear()를 부르려면
// IMemoryCache에는 없는 그 메서드가 필요하다.
builder.Services.AddKeyedSingleton<MemoryCache>(CachingKmsKeyOperations.CacheServiceKey, (_, _) =>
	new MemoryCache(new MemoryCacheOptions { SizeLimit = CachingKmsKeyOperations.DecryptCacheSizeLimit }));
builder.Services.AddKeyedSingleton<IMemoryCache>(CachingKmsKeyOperations.CacheServiceKey, (sp, key) =>
	sp.GetRequiredKeyedService<MemoryCache>(key));
builder.Services.AddSingleton<IDecryptCacheAdmin, DecryptCacheAdmin>();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
builder.Services.AddScoped<CircuitHandler, RevokedSessionCircuitHandler>();

builder.Services.AddAuthentication(options =>
	{
		options.DefaultScheme = IdentityConstants.ApplicationScheme;
		options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
	})
	.AddIdentityCookies();

builder.AddNpgsqlDbContext<ApplicationDbContext>("s3envmanagerdb");
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

// DataProtection 키링을 Postgres에 영속화한다 - 안 하면 컨테이너 재시작마다 키가 사라져
// 로그인 세션이 무효화된다.
builder.Services.AddDataProtection()
	.PersistKeysToDbContext<ApplicationDbContext>();

// AssemblyVersion이 커밋마다 바뀌는 빌드 정책(Directory.Build.targets 참고) 때문에, 이전
// 배포가 영속화한 커스텀 XmlDecryptor 타입 참조를 새 배포가 못 찾아 시작 직후 크래시하는
// 문제를 막는다 - VersionTolerantActivator.cs 참고.
VersionTolerantActivator.ReplaceDefault(builder.Services);

// 위 영속화만으로는 키가 평문 저장된다 - 인증서(XmlEncryptor/Decryptor)로 감싸고, 인증서
// 자체는 PFX로 DB에 저장하되 비밀번호만 DB 밖에서 관리한다. 비밀번호 미설정 시 보호 없이 동작.
var dataProtectionCertificateCache = new DataProtectionCertificateCache();
builder.Services.AddSingleton(dataProtectionCertificateCache);
builder.Services.Configure<DataProtectionCertificateOptions>(
	builder.Configuration.GetSection("DataProtectionCertificate"));
var dataProtectionCertificatePassword = builder.Configuration["DataProtectionCertificate:Password"];
if (!string.IsNullOrEmpty(dataProtectionCertificatePassword))
{
	builder.Services.AddOptions<KeyManagementOptions>()
		.PostConfigure(options =>
			options.XmlEncryptor = new CachedCertificateXmlEncryptor(dataProtectionCertificateCache));
	builder.Services.AddHostedService<DataProtectionCertificateRotationBackgroundService>();
}

builder.Services.AddIdentityCore<ApplicationUser>(options =>
{
	// IdentityNoOpEmailSender는 실제로 메일을 보내지 않는다 - true로 두면 회원가입 직후
	// 다시 로그인할 방법이 없어진다.
	options.SignIn.RequireConfirmedAccount = false;
	options.Stores.SchemaVersion = ApplicationIdentitySchema.Version;

	options.Password.RequiredLength = 10;
	options.Password.RequireDigit = false;
	options.Password.RequireLowercase = false;
	options.Password.RequireUppercase = false;
	options.Password.RequireNonAlphanumeric = false;

	options.Lockout.AllowedForNewUsers = true;
	options.Lockout.MaxFailedAccessAttempts = 5;
	options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
})
	.AddRoles<IdentityRole>()
	.AddEntityFrameworkStores<ApplicationDbContext>()
	.AddSignInManager()
	.AddDefaultTokenProviders()
	.AddErrorDescriber<KoreanIdentityErrorDescriber>();
builder.Services.Configure<SecurityStampValidatorOptions>(
	options => options.ValidationInterval = SessionRevalidation.Interval);

builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityNoOpEmailSender>();

// 부트스트랩 자격증명은 admin(unkeyed)/app(keyed) 두 role로 나뉜다 - app 자격증명이 유출돼도
// app CMK Encrypt만 가능해 아무것도 복호화할 수 없다. 둘 다 AwsBootstrapCredentialStore로
// DB에 암호화 저장되고 기동 시 오버라이드에 적용된다.
var runtimeAwsCredentialsOverride = new RuntimeAwsCredentialsOverride();
builder.Services.AddSingleton<IRuntimeAwsCredentialsOverride>(runtimeAwsCredentialsOverride);
builder.Services.AddKeyedSingleton<IRuntimeAwsCredentialsOverride>(
	CmkRole.App, new RuntimeAwsCredentialsOverride());
var awsOptions = builder.Configuration.GetAWSOptions();
awsOptions.Credentials = new OverridableAwsCredentials(runtimeAwsCredentialsOverride);
builder.Services.AddDefaultAWSOptions(awsOptions);
builder.Services.AddAWSService<IAmazonKeyManagementService>();
builder.Services.AddAWSService<IAmazonIdentityManagementService>();
builder.Services.AddAWSService<IAmazonSecurityTokenService>();
builder.Services.AddKeyedSingleton<IAmazonKeyManagementService>(CmkRole.App, (sp, _) =>
{
	var appOverride = sp.GetRequiredKeyedService<IRuntimeAwsCredentialsOverride>(CmkRole.App);
	var adminOverride = sp.GetRequiredService<IRuntimeAwsCredentialsOverride>();
	var appAwsOptions = builder.Configuration.GetAWSOptions();
	// app 자격증명이 없으면 admin으로 대신 시도한다(admin 정책에 app CMK Encrypt가 포함돼 있음).
	appAwsOptions.Credentials = new OverridableAwsCredentials(appOverride, adminOverride);
	return appAwsOptions.CreateServiceClient<IAmazonKeyManagementService>();
});
builder.Services.AddKeyedSingleton<IKmsKeyOperations>(CmkRole.App, (sp, _) =>
	new CachingKmsKeyOperations(
		new AwsKmsKeyOperations(sp.GetRequiredKeyedService<IAmazonKeyManagementService>(CmkRole.App)),
		sp.GetRequiredKeyedService<IMemoryCache>(CachingKmsKeyOperations.CacheServiceKey),
		sp.GetRequiredService<KmsMetrics>()));
builder.Services.AddScoped<IAwsBootstrapCredentialStore, AwsBootstrapCredentialStore>();

builder.Services.AddScoped<IKmsKeyAdministration, AwsKmsKeyAdministration>();
builder.Services.AddScoped<IBootstrapAppIdentityProvisioner, AwsBootstrapAppIdentityProvisioner>();
builder.Services.AddScoped<IAwsAutoProvisioningService, AwsAutoProvisioningService>();

// 주 저장소(항상 AWS S3)는 화면에서 명시적으로 저장해야 동작한다 - 배포 설정 기본 엔드포인트로
// 암묵적으로 폴백하지 않는다.
builder.Services.AddSingleton<IRuntimePrimaryStorageOverride, RuntimePrimaryStorageOverride>();
builder.Services.AddScoped<IPrimaryStorageSettingsStore, PrimaryStorageSettingsStore>();
builder.Services.AddSingleton<IAmazonS3ClientProvider, AmazonS3ClientProvider>();

builder.Services.AddScoped<IBucketComplianceOperations, S3BucketComplianceOperations>();
builder.Services.AddScoped<IBucketSelfHealService, BucketSelfHealService>();
builder.Services.AddScoped<IAppRegistrationService, AppRegistrationService>();
builder.Services.AddScoped<IKmsKeyOperations>(sp =>
	new CachingKmsKeyOperations(
		new AwsKmsKeyOperations(sp.GetRequiredService<IAmazonKeyManagementService>()),
		sp.GetRequiredKeyedService<IMemoryCache>(CachingKmsKeyOperations.CacheServiceKey),
		sp.GetRequiredService<KmsMetrics>()));
builder.Services.AddScoped<ISecretObjectStore, S3SecretObjectStore>();
builder.Services.AddSingleton<IReusableDataKeyCache>(sp =>
	new ReusableDataKeyCache(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<KmsMetrics>()));
builder.Services.AddScoped<ISecretBundleService, SecretBundleService>();
builder.Services.AddSingleton<IDataKeyCache, DataKeyCache>();
builder.Services.AddScoped<IAppSecretKeyCipher, AppSecretKeyCipher>();
builder.Services.AddScoped<IAppCredentialProvisioner, IamAppCredentialProvisioner>();
builder.Services.AddScoped<IAppCredentialService, AppCredentialService>();
builder.Services.Configure<CmkBootstrapOptions>(builder.Configuration.GetSection("Cmk"));
builder.Services.Configure<InitialAdminSetupOptions>(builder.Configuration.GetSection("InitialAdminSetup"));
builder.Services.AddScoped<IUserRoleService, UserRoleService>();
builder.Services.AddSingleton<IBucketHealthStatusStore, BucketHealthStatusStore>();
builder.Services.AddHostedService<BucketSelfHealBackgroundService>();
builder.Services.AddScoped<IAppDeletionService, AppDeletionService>();
builder.Services.AddHostedService<AppPurgeBackgroundService>();
builder.Services.AddScoped<IAuditLogger, AuditLogger>();
builder.Services.AddHostedService<AuditLogRetentionBackgroundService>();
builder.Services.AddScoped<ICmkRegistryService, CmkRegistryService>();
builder.Services.AddScoped<IDataKeyRotationSettingsService, DataKeyRotationSettingsService>();
builder.Services.AddScoped<IFeatureSwitchService, FeatureSwitchService>();
builder.Services.AddHostedService<DataKeyRotationBackgroundService>();
builder.Services.AddScoped<IDbBackupAccountService, DbBackupAccountService>();
builder.Services.AddScoped<IUserNotificationSettingsService, UserNotificationSettingsService>();
builder.Services.AddScoped<IUserNotificationAlertSwitchService, UserNotificationAlertSwitchService>();
builder.Services.AddHttpClient<IDiscordNotifier, DiscordNotifier>();
builder.Services.AddHostedService<KeyExpirationNotificationBackgroundService>();
builder.Services.AddScoped<ISharedSecretService, SharedSecretService>();
builder.Services.AddScoped<ISharedSecretReferenceService, SharedSecretReferenceService>();

var app = builder.Build();

// Identity 역할 시드/초기 관리자 승격은 S3EnvManager.MigrationService가 먼저 실행해 끝내둔다.
using (var scope = app.Services.CreateScope())
{
	var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
	var timeProvider = scope.ServiceProvider.GetRequiredService<TimeProvider>();

	// DataProtection 인증서 캐시를 다른 Protect/Unprotect 호출보다 먼저 채운다 - 아래
	// AwsBootstrapCredentialStore.GetAsync()가 기존 암호화된 자격증명을 복호화하려면 필요하다.
	if (!string.IsNullOrEmpty(dataProtectionCertificatePassword))
	{
		var dataProtectionCertificateOptions = scope.ServiceProvider
			.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataProtectionCertificateOptions>>()
			.Value;
		var loadedCertificates = await DataProtectionCertificateStore.LoadAllAsync(
			db, dataProtectionCertificatePassword);
		if (loadedCertificates.Count == 0)
		{
			var issuedCertificate = await DataProtectionCertificateStore.IssueAndSaveAsync(
				db, dataProtectionCertificatePassword, dataProtectionCertificateOptions.ValidityYears,
				timeProvider);
			dataProtectionCertificateCache.ReplaceSnapshot([issuedCertificate]);
		}
		else
		{
			dataProtectionCertificateCache.ReplaceSnapshot(loadedCertificates);
		}
	}

	// DB에 저장된 admin/app 부트스트랩 자격증명을 다른 AWS/KMS 호출보다 먼저 오버라이드에 적용한다.
	var credentialStore = scope.ServiceProvider.GetRequiredService<IAwsBootstrapCredentialStore>();
	var adminCredentialOverride = scope.ServiceProvider.GetRequiredService<IRuntimeAwsCredentialsOverride>();
	var appCredentialOverride = scope.ServiceProvider
		.GetRequiredKeyedService<IRuntimeAwsCredentialsOverride>(CmkRole.App);
	// Unreadable이면 오버라이드를 세우지 않는다 - 그 경우 AWS SDK 기본 자격증명 체인으로
	// 폴백하므로, 의도치 않은 자격증명으로 도는 상태임을 로그로 남긴다(스토어도 이미 에러를 남긴다).
	var storedAdminCredential = await credentialStore.GetAsync(CmkRole.Admin);
	if (storedAdminCredential.Status == BootstrapCredentialStatus.Available)
	{
		adminCredentialOverride.Set(
			storedAdminCredential.AccessKeyId!, storedAdminCredential.SecretAccessKey!);
	}
	else if (storedAdminCredential.Status == BootstrapCredentialStatus.Unreadable)
	{
		app.Logger.LogWarning(
			"admin 부트스트랩 자격증명을 쓸 수 없어 AWS SDK 기본 자격증명 체인으로 동작합니다 - " +
			"의도한 자격증명이 아닐 수 있습니다.");
	}

	var storedAppCredential = await credentialStore.GetAsync(CmkRole.App);
	if (storedAppCredential.Status == BootstrapCredentialStatus.Available)
	{
		appCredentialOverride.Set(
			storedAppCredential.AccessKeyId!, storedAppCredential.SecretAccessKey!);
	}

	// 주 저장소 엔드포인트도 같은 시점에 적용한다.
	var primaryStorageSettingsStore = scope.ServiceProvider
		.GetRequiredService<IPrimaryStorageSettingsStore>();
	var primaryStorageOverride = scope.ServiceProvider.GetRequiredService<IRuntimePrimaryStorageOverride>();
	var storedPrimaryStorage = await primaryStorageSettingsStore.GetAsync();
	if (storedPrimaryStorage is not null)
	{
		primaryStorageOverride.Set(storedPrimaryStorage);
	}

	var cmkOptions = scope.ServiceProvider
		.GetRequiredService<Microsoft.Extensions.Options.IOptions<CmkBootstrapOptions>>();
	await CmkBootstrapService.EnsureBootstrapCmksSeededAsync(db, cmkOptions.Value, timeProvider);

	var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
	var initialAdminSetupOptions = scope.ServiceProvider
		.GetRequiredService<Microsoft.Extensions.Options.IOptions<InitialAdminSetupOptions>>();
	await InitialAdminSetupTokenService.LogIfBootstrapPendingAsync(
		db, userManager, initialAdminSetupOptions.Value, app.Logger, timeProvider);

	// AutoProvisioningSelfHeal이 켜져 있고 admin 자격증명이 있으면 부트스트랩 리소스를 재확인한다.
	// 기본은 꺼져 있고, 실패해도 기동을 막지 않는다.
	//
	// IsEnabledAsync 자체도 try 안에 둔다 - 조건식에 두면 그 호출이 실패했을 때 "실패해도 기동을
	// 막지 않는다"는 이 가드가 자기 조건식은 못 지켜 호스트가 죽는다.
	try
	{
		var featureSwitchService = scope.ServiceProvider.GetRequiredService<IFeatureSwitchService>();
		if (adminCredentialOverride.IsSet &&
			await featureSwitchService.IsEnabledAsync(
				S3EnvManager.Database.Models.FeatureSwitchKeys.AutoProvisioningSelfHeal))
		{
			var autoProvisioningService = scope.ServiceProvider
				.GetRequiredService<IAwsAutoProvisioningService>();
			await autoProvisioningService.EnsureProvisionedAsync(
				new ProvisioningRequest(Bucket: "", Region: "", CreateBucketIfMissing: false),
				actorUserId: null, includeBucketProvisioning: false);
		}
	}
	catch (Exception ex)
	{
		app.Logger.LogWarning(ex,
			"AutoProvisioningSelfHeal 기동 시 자동 재확인에 실패했습니다 - " +
			"다음 기동이나 /settings/bootstrap에서 수동으로 재시도할 수 있습니다.");
	}

	// pg_dump 전용 읽기 전용 계정은 최초 설치 시에만 생성한다 - 이미 있으면 회전시키지 않는다
	// (자동화가 같은 비밀번호를 계속 참조하므로).
	//
	// 이 경로는 admin CMK로 KMS를 부른다(비밀번호를 암호화 저장하므로). KMS 접근 불가, CMK가
	// AWS에서 비활성화/삭제, 자격증명 만료 중 하나만 걸려도 예외가 올라와 호스트가 죽었다 -
	// 백업 계정 하나 때문에 앱 전체가 안 뜰 이유가 없고, 관리자가 화면에서 다시 만들 수 있다.
	// catch를 서비스가 아니라 여기 둔다 - CreateOrRotateAsync는 관리자의 명시적 회전
	// 요청(RotateNowAsync)과 공유하는 코드라, 그쪽에서는 실패가 화면에 그대로 보여야 한다.
	try
	{
		var dbBackupAccountService = scope.ServiceProvider.GetRequiredService<IDbBackupAccountService>();
		await dbBackupAccountService.EnsureAsync();
	}
	catch (Exception ex)
	{
		app.Logger.LogWarning(ex,
			"pg_dump 전용 백업 계정 생성에 실패했습니다 - 기동은 계속합니다. " +
			"/admin/db-backup-account에서 상태를 확인하고 다시 시도하세요.");
	}
}

if (app.Environment.IsDevelopment())
{
	app.UseMigrationsEndPoint();
}
else
{
	app.UseExceptionHandler("/Error", createScopeForErrors: true);
	app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseHttpsRedirection();

// 브라우저 Accept-Language(=OS 언어 설정)에 맞춰 날짜 형식·달력 표기를 정한다.
// Blazor Server 회로는 연결 요청 시점의 CurrentCulture를 그대로 이어받는다.
// 국가 지정 문화권과 언어 중립 문화권을 함께 둔다. Chrome 일본어는 "ja"만 보내는 등
// 중립 문화권만 오는 경우가 있고, "de-AT" 같은 미등록 지역은 부모("de")로 대체된다.
string[] supportedCultures =
[
	"ko-KR", "ko",
	"en-US", "en",
	"ja-JP", "ja",
	"zh-CN", "zh-Hans",
	"zh-TW", "zh-Hant",
	"de-DE", "de",
	"fr-FR", "fr",
	"es-ES", "es",
];
app.UseRequestLocalization(new RequestLocalizationOptions()
	.SetDefaultCulture(supportedCultures[0])
	.AddSupportedCultures(supportedCultures)
	.AddSupportedUICultures(supportedCultures));

// 명시하지 않으면 WebApplication이 파이프라인 맨 앞에만 자동으로 넣어, 위의 상태 코드 재실행이
// 거치지 않는다 - 그러면 인가 메타데이터가 있는 /not-found가 404 대신 500이 된다.
app.UseAuthentication();
app.UseAuthorization();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
	.AddInteractiveServerRenderMode();

app.MapAdditionalIdentityEndpoints();

app.MapDefaultEndpoints();

app.Run();
