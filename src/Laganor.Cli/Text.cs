using System.Globalization;
using System.Resources;

namespace Laganor.Cli;

internal static class TextKeys
{
    public const string VersionLine = nameof(VersionLine);
    public const string Usage = nameof(Usage);
    public const string DecryptHelp = nameof(DecryptHelp);
    public const string InspectHelp = nameof(InspectHelp);
    public const string ExitCodes = nameof(ExitCodes);
    public const string FactFormatVersion = nameof(FactFormatVersion);
    public const string FactAlgorithm = nameof(FactAlgorithm);
    public const string FactKeyId = nameof(FactKeyId);
    public const string FactChunkSize = nameof(FactChunkSize);
    public const string DecryptSucceeded = nameof(DecryptSucceeded);
    public const string DecryptDecompressed = nameof(DecryptDecompressed);
    public const string PassphrasePrompt = nameof(PassphrasePrompt);
    public const string HelpHint = nameof(HelpHint);
    public const string ErrorUnknownCommand = nameof(ErrorUnknownCommand);
    public const string ErrorUnknownOption = nameof(ErrorUnknownOption);
    public const string ErrorUnexpectedArgument = nameof(ErrorUnexpectedArgument);
    public const string ErrorMissingValue = nameof(ErrorMissingValue);
    public const string ErrorDuplicateOption = nameof(ErrorDuplicateOption);
    public const string ErrorMissingOption = nameof(ErrorMissingOption);
    public const string ErrorKeySource = nameof(ErrorKeySource);
    public const string ErrorPassphraseFileWithoutEscrow = nameof(ErrorPassphraseFileWithoutEscrow);
    public const string ErrorSecretArgument = nameof(ErrorSecretArgument);
    public const string ErrorUnknownLanguage = nameof(ErrorUnknownLanguage);
    public const string ErrorSameInputOutput = nameof(ErrorSameInputOutput);
    public const string ErrorOutputExists = nameof(ErrorOutputExists);
    public const string ErrorDecompressFailed = nameof(ErrorDecompressFailed);
    public const string ErrorWrongKey = nameof(ErrorWrongKey);
    public const string ErrorWrongKeyIds = nameof(ErrorWrongKeyIds);
    public const string ErrorCorrupted = nameof(ErrorCorrupted);
    public const string ErrorTruncated = nameof(ErrorTruncated);
    public const string ErrorUnsupportedFormat = nameof(ErrorUnsupportedFormat);
    public const string ErrorBadPassphrase = nameof(ErrorBadPassphrase);
    public const string ErrorInvalidEscrow = nameof(ErrorInvalidEscrow);
    public const string ErrorInvalidKeyFile = nameof(ErrorInvalidKeyFile);
    public const string ErrorPassphraseFile = nameof(ErrorPassphraseFile);
    public const string ErrorIo = nameof(ErrorIo);
    public const string ErrorUnexpected = nameof(ErrorUnexpected);
    public const string ErrorInterrupted = nameof(ErrorInterrupted);
    public const string SetupTokenHelp = nameof(SetupTokenHelp);
    public const string ResetPasswordHelp = nameof(ResetPasswordHelp);
    public const string SetupTokenShown = nameof(SetupTokenShown);
    public const string PrepareServiceDone = nameof(PrepareServiceDone);
    public const string PrepareServiceDoneForAccount = nameof(PrepareServiceDoneForAccount);
    public const string PrepareServiceHelp = nameof(PrepareServiceHelp);
    public const string PrepareServicePort = nameof(PrepareServicePort);
    public const string PrepareServicePortKept = nameof(PrepareServicePortKept);
    public const string SetupTokenRegenerated = nameof(SetupTokenRegenerated);
    public const string NewPasswordPrompt = nameof(NewPasswordPrompt);
    public const string ConfirmPasswordPrompt = nameof(ConfirmPasswordPrompt);
    public const string PasswordReset = nameof(PasswordReset);
    public const string ErrorBootstrap = nameof(ErrorBootstrap);
    public const string ErrorPortInvalid = nameof(ErrorPortInvalid);
    public const string ErrorDataDirectoryMissing = nameof(ErrorDataDirectoryMissing);
    public const string ErrorDataDirectoryAccess = nameof(ErrorDataDirectoryAccess);
    public const string ErrorDataDirectoryPrepare = nameof(ErrorDataDirectoryPrepare);
    public const string ErrorDatabaseNotCurrent = nameof(ErrorDatabaseNotCurrent);
    public const string ErrorVault = nameof(ErrorVault);
    public const string ErrorSetupCompleted = nameof(ErrorSetupCompleted);
    public const string ErrorUserNotFound = nameof(ErrorUserNotFound);
    public const string ErrorPasswordMismatch = nameof(ErrorPasswordMismatch);
    public const string ErrorPasswordRejected = nameof(ErrorPasswordRejected);
    public const string PasswordRuleRequired = nameof(PasswordRuleRequired);
    public const string PasswordRuleTooShort = nameof(PasswordRuleTooShort);
    public const string PasswordRuleTooLong = nameof(PasswordRuleTooLong);
    public const string PasswordRuleMatchesUserName = nameof(PasswordRuleMatchesUserName);
    public const string PasswordRuleInvalidCharacters = nameof(PasswordRuleInvalidCharacters);
    public const string CatalogHelp = nameof(CatalogHelp);
    public const string CatalogRebuilt = nameof(CatalogRebuilt);
    public const string CatalogProblem = nameof(CatalogProblem);
    public const string CatalogProblems = nameof(CatalogProblems);
    public const string ErrorTargetNotFound = nameof(ErrorTargetNotFound);
    public const string ErrorStorage = nameof(ErrorStorage);
    public const string PasswordRuleCompromised = nameof(PasswordRuleCompromised);
    public const string ResetSecondFactorHelp = nameof(ResetSecondFactorHelp);
    public const string SecondFactorReset = nameof(SecondFactorReset);
    public const string SecondFactorNotEnabled = nameof(SecondFactorNotEnabled);
    public const string NetworkHelp = nameof(NetworkHelp);
    public const string LocalHelp = nameof(LocalHelp);
    public const string ErrorUserSignsInWithSso = nameof(ErrorUserSignsInWithSso);
    public const string SsoDisabled = nameof(SsoDisabled);
    public const string SsoAlreadyOff = nameof(SsoAlreadyOff);
    public const string SsoHelp = nameof(SsoHelp);
    public const string ErrorStagingOtherMachine = nameof(ErrorStagingOtherMachine);
    public const string ErrorStagingNothing = nameof(ErrorStagingNothing);
    public const string ErrorStagingInvalid = nameof(ErrorStagingInvalid);
    public const string StagingCommands = nameof(StagingCommands);
    public const string StagingUndo = nameof(StagingUndo);
    public const string StagingConfirm = nameof(StagingConfirm);
    public const string StagingConfirmWord = nameof(StagingConfirmWord);
    public const string StagingNotApplied = nameof(StagingNotApplied);
    public const string StagingApplied = nameof(StagingApplied);
    public const string StagingFailed = nameof(StagingFailed);
    public const string StagingNotReported = nameof(StagingNotReported);
    public const string StagingHelp = nameof(StagingHelp);
    public const string ErrorProfilesFile = nameof(ErrorProfilesFile);
    public const string ErrorProfileName = nameof(ErrorProfileName);
    public const string ErrorServerAddress = nameof(ErrorServerAddress);
    public const string ErrorServerInsecure = nameof(ErrorServerInsecure);
    public const string ErrorServerUnreachable = nameof(ErrorServerUnreachable);
    public const string ErrorServer = nameof(ErrorServer);
    public const string ErrorCaFile = nameof(ErrorCaFile);
    public const string ErrorNoServer = nameof(ErrorNoServer);
    public const string ErrorNotSignedIn = nameof(ErrorNotSignedIn);
    public const string ErrorCredentialUnreadable = nameof(ErrorCredentialUnreadable);
    public const string ErrorTokenEmpty = nameof(ErrorTokenEmpty);
    public const string ErrorNoSession = nameof(ErrorNoSession);
    public const string TokenPrompt = nameof(TokenPrompt);
    public const string PasswordPrompt = nameof(PasswordPrompt);
    public const string AuthenticatorCodePrompt = nameof(AuthenticatorCodePrompt);
    public const string RecoveryCodePrompt = nameof(RecoveryCodePrompt);
    public const string SignedInToken = nameof(SignedInToken);
    public const string SignedInSession = nameof(SignedInSession);
    public const string SignedOut = nameof(SignedOut);
    public const string SignedOutToken = nameof(SignedOutToken);
    public const string SignedOutNothing = nameof(SignedOutNothing);
    public const string StatusLine = nameof(StatusLine);
    public const string ProfileDefault = nameof(ProfileDefault);
    public const string ProfilesEmpty = nameof(ProfilesEmpty);
    public const string AuthToken = nameof(AuthToken);
    public const string AuthSession = nameof(AuthSession);
    public const string ColumnProfile = nameof(ColumnProfile);
    public const string ColumnServer = nameof(ColumnServer);
    public const string ColumnUser = nameof(ColumnUser);
    public const string ColumnRole = nameof(ColumnRole);
    public const string ColumnSignIn = nameof(ColumnSignIn);
    public const string ErrorArguments = nameof(ErrorArguments);
    public const string ErrorBodyJson = nameof(ErrorBodyJson);
    public const string ErrorSetSyntax = nameof(ErrorSetSyntax);
    public const string ErrorSetSecret = nameof(ErrorSetSecret);
    public const string SecretPrompt = nameof(SecretPrompt);
    public const string ErrorOutputFileRequired = nameof(ErrorOutputFileRequired);
    public const string FileWritten = nameof(FileWritten);
    public const string RequestDone = nameof(RequestDone);
    public const string PageLine = nameof(PageLine);
    public const string OperationWaiting = nameof(OperationWaiting);
    public const string OperationFinished = nameof(OperationFinished);
    public const string OperationFinishedWithReason = nameof(OperationFinishedWithReason);
    public const string StateSucceeded = nameof(StateSucceeded);
    public const string StateCompletedWithErrors = nameof(StateCompletedWithErrors);
    public const string StateCancelled = nameof(StateCancelled);
    public const string StateFailed = nameof(StateFailed);
    public const string LoginHelp = nameof(LoginHelp);
    public const string LogoutHelp = nameof(LogoutHelp);
    public const string StatusHelp = nameof(StatusHelp);
    public const string ProfilesHelp = nameof(ProfilesHelp);
    public const string GroupHelpHeader = nameof(GroupHelpHeader);
    public const string CommandHelpUsage = nameof(CommandHelpUsage);
    public const string CommandHelpOptions = nameof(CommandHelpOptions);
    public const string CommandHelpBody = nameof(CommandHelpBody);
    public const string CommandHelpBodySecret = nameof(CommandHelpBodySecret);
    public const string CommandHelpCommon = nameof(CommandHelpCommon);
    public const string CommandHelpSession = nameof(CommandHelpSession);
    public const string ErrorUnknownAction = nameof(ErrorUnknownAction);
    public const string ErrorGroupAction = nameof(ErrorGroupAction);
    public const string NetworkShowEmpty = nameof(NetworkShowEmpty);
    public const string NetworkShowHeader = nameof(NetworkShowHeader);
    public const string NetworkShowLine = nameof(NetworkShowLine);
    public const string NetworkReset = nameof(NetworkReset);
    public const string NetworkResetNothing = nameof(NetworkResetNothing);

    public static IReadOnlyList<string> All { get; } = typeof(TextKeys)
        .GetFields()
        .Where(f => f.IsLiteral)
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToList();
}

internal sealed class Text
{
    private static readonly ResourceManager _resources = new("Laganor.Cli.Resources.Strings", typeof(Text).Assembly);

    public Text(CultureInfo culture)
    {
        Culture = culture;
    }

    public CultureInfo Culture { get; }

    public string this[string key]
        => _resources.GetString(key, Culture) ?? throw new InvalidOperationException($"The text resource {key} is missing.");

    public string Format(string key, params object?[] arguments) => string.Format(Culture, this[key], arguments);
}
