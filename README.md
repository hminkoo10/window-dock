# 창을 지배하는 강한 사람이 돼라

Windows에서 단축키로 선택한 프로그램의 창을 숨겼다가 되돌리는 앱입니다.

## 설치

1. [Microsoft .NET 10 다운로드](https://dotnet.microsoft.com/ko-kr/download/dotnet/10.0)에서 **Desktop Runtime → Windows x64**를 설치하세요. 이미 설치돼 있으면 다음 단계로 넘어가세요.
2. [WindowDock-Setup-win-x64.exe](https://github.com/hminkoo10/window-dock/releases/latest/download/WindowDock-Setup-win-x64.exe)를 실행하세요.
3. 시작 메뉴에서 **창을 지배하는 강한 사람이 돼라**를 여세요.

업데이트하거나 제거하기 전에 트레이 메뉴에서 **복원하고 종료**를 누르세요. 제거는 **Windows 설정 → 앱 → 설치된 앱**에서 할 수 있습니다.

## 사용법

숨길 프로그램에 체크하세요.

| 기본 단축키 | 동작 |
| --- | --- |
| `Ctrl+Alt+H` | 선택한 프로그램의 창 숨기기 / 복원 |
| `Ctrl+Alt+J` | 지금 보고 있는 창 숨기기 |
| `Ctrl+Alt+Shift+H` | 숨긴 창 모두 복원 |

**설정 → 전역 단축키**에서 각 버튼을 누른 뒤 원하는 키 조합을 입력하세요. `Ctrl`, `Alt`, `Win` 중 하나를 포함해야 합니다.

**설정 → 창 숨기기 → 숨긴 앱 다시 열기 제한**을 켜면 숨긴 앱을 다시 열어도 새 창이 숨겨집니다. 프로그램 목록의 **복원** 또는 **모두 복원**을 누르거나 복원 단축키를 쓰면 제한이 풀립니다. 제한은 이 앱이 실행 중일 때 적용되며, 앱을 다시 열 때 Windows 프로세스는 시작될 수 있습니다.

**설정 → 창 투명도**에서 앱 창의 불투명도를 45~100%로 조절할 수 있습니다. 설정값은 다시 실행할 때도 적용됩니다.

창을 닫으면 기본적으로 시스템 트레이로 이동합니다. 트레이 아이콘을 더블클릭하면 창이 열립니다. **복원하고 종료**를 누르면 숨긴 창을 복원한 뒤 앱이 종료됩니다. 비정상 종료 후 다시 실행해도 복원을 시도합니다.

**설정 → 시작 및 종료 → Windows 로그인 시 자동 실행**을 켜면 현재 계정에 로그인할 때 앱이 열립니다. Windows 설정의 시작 프로그램 허용 상태가 우선합니다.

## 업데이트

왼쪽 아래 **업데이트 확인**을 누르면 새 버전을 확인합니다. 새 버전이 있으면 버튼이 **업데이트 설치**로 바뀝니다. 이 버튼을 누르면 파일을 받은 뒤 앱을 종료하고 설치를 시작합니다.

설치판은 앱을 열 때와 실행 중 6시간마다 GitHub의 새 릴리스를 확인합니다. **설정 → 업데이트**에서 자동 확인을 끄거나 **지금 설치**를 누를 수 있습니다.

**앱을 종료할 때 자동 설치**를 켜면 새 설치 파일을 미리 받고, 앱을 종료할 때 업데이트합니다. 설치 파일은 실행 전에 GitHub 릴리스의 SHA-256 값과 대조합니다.

실행 파일은 Windows x64용입니다. 작업 표시줄에 고정한 바로가기는 계속 표시됩니다. 관리자 권한 앱, 일부 시스템 앱과 다른 가상 데스크톱의 창은 지원 범위에서 제외됩니다.

## 소스 빌드

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained false -p:DebugType=None -o publish
```

설치 파일은 게시 후 Inno Setup 6.7.4의 `ISCC.exe Installer.iss`로 빌드합니다.

## CI/CD

GitHub Actions는 `main` 푸시와 PR에서 업데이트 검증 및 Windows 설치·제거 테스트를 실행합니다. 통과한 설치 파일은 해당 실행의 **Artifacts**에서 받을 수 있습니다.

공식 배포는 `WindowDock.csproj`의 버전을 올리고 같은 버전의 `vX.Y.Z` 태그를 푸시하면 시작합니다. SignPath에서 앱과 제거 프로그램, 완성된 설치 파일 순으로 두 건의 서명 요청을 승인하면 Actions가 서명과 설치를 검증한 뒤 GitHub Releases에 게시합니다. 게시 작업만 실패했다면 해당 작업을 다시 실행해 같은 서명 파일을 사용하세요.

SignPath 승인 후 프로젝트에 GitHub.com 빌드 시스템을 연결하고, [`windows-payload`](.github/signpath/windows-payload.xml)와 [`windows-installer`](.github/signpath/windows-installer.xml) 아티팩트 구성을 등록하세요. 서명 정책에서 이 저장소의 `v*` 릴리스 태그를 허용합니다. GitHub 저장소의 Actions 변수에 `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_SIGNING_POLICY_SLUG`를 등록하고, 해당 정책에 제출 권한이 있는 토큰을 Actions 시크릿 `SIGNPATH_API_TOKEN`에 등록합니다.

## Code signing policy

공식 릴리스를 위한 무료 코드 서명은 SignPath 심사 승인 후 활성화됩니다. Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- 커미터, 리뷰어, 서명 승인자 모두 저장소 관리자 [hminkoo10](https://github.com/hminkoo10)입니다.
- 설치판은 업데이트 확인과 다운로드에 GitHub를 사용합니다. 창 제목, 실행 중인 프로그램 목록, 단축키 설정은 PC에만 남습니다. 자동 확인과 종료 시 자동 설치는 앱 설정에서 끌 수 있습니다.

## 라이선스

Copyright © 2026 hminkoo10. 이 프로젝트는 [GNU Affero General Public License v3.0](LICENSE)으로 배포됩니다. 설치 파일과 해당 버전의 소스 코드는 [GitHub Releases](https://github.com/hminkoo10/window-dock/releases)에서 받을 수 있습니다.
