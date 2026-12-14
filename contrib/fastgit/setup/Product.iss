; Brand this distribution separately from the bundled Git version.
#define FASTGIT_AUTHOR 'jiangxiaoxu'
#define FASTGIT_TITLE 'FastGit ' + FASTGIT_VERSION
#define FASTGIT_CREDIT FASTGIT_TITLE + ' by ' + FASTGIT_AUTHOR
#define FASTGIT_BASE 'Git for Windows ' + APP_VERSION

[Setup]
; Keep the existing Git_is1 uninstaller and saved setup choices.
AppId={#APP_NAME}
AppName=FastGit
AppVersion={#FASTGIT_VERSION}
AppVerName={#FASTGIT_TITLE} ({#FASTGIT_BASE})
AppPublisher={#FASTGIT_AUTHOR}
AppPublisherURL=https://github.com/{#FASTGIT_AUTHOR}
AppSupportURL=https://github.com/{#FASTGIT_AUTHOR}/FastGit
UninstallDisplayName={#FASTGIT_TITLE}
VersionInfoCompany={#FASTGIT_AUTHOR}
VersionInfoProductName=FastGit
VersionInfoProductVersion={#FASTGIT_VERSION}.0
VersionInfoProductTextVersion={#FASTGIT_VERSION}
; The setup stub only stores 60 characters in FileDescription.
VersionInfoDescription={#FASTGIT_CREDIT} (based on Git for Windows)

[Messages]
SetupAppTitle={#FASTGIT_TITLE} Setup
SetupWindowTitle={#FASTGIT_TITLE} Setup
BeveledLabel={#FASTGIT_CREDIT}
WelcomeLabel1=Welcome to {#FASTGIT_TITLE} Setup
WelcomeLabel2={#FASTGIT_CREDIT}%n%nIndependent build based on {#FASTGIT_BASE}.
; The license page remains visible even when an upgrade skips other pages.
WizardInfoBefore={#FASTGIT_CREDIT}
InfoBeforeLabel=Independent build based on {#FASTGIT_BASE}.
FinishedHeadingLabel={#FASTGIT_TITLE} Setup
FinishedLabel={#FASTGIT_CREDIT} has been installed.
FinishedLabelNoIcons={#FASTGIT_CREDIT} has been installed.
