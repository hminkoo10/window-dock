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
| `Ctrl+Alt+Shift+H` | 숨긴 창 모두 복원 |

**설정 → 전역 단축키**에서 각 버튼을 누른 뒤 원하는 키 조합을 입력하세요. `Ctrl`, `Alt`, `Win` 중 하나를 포함해야 합니다.

**설정 → 창 투명도**에서 앱 창의 불투명도를 45~100%로 조절할 수 있습니다. 설정값은 다시 실행할 때도 적용됩니다.

창을 닫으면 기본적으로 시스템 트레이로 이동합니다. 트레이 아이콘을 더블클릭하면 창이 열립니다. **복원하고 종료**를 누르면 숨긴 창을 복원한 뒤 앱이 종료됩니다. 비정상 종료 후 다시 실행해도 복원을 시도합니다.

**설정 → 시작 및 종료 → Windows 로그인 시 자동 실행**을 켜면 현재 계정에 로그인할 때 앱이 열립니다. Windows 설정의 시작 프로그램 허용 상태가 우선합니다.

## 업데이트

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

배포할 때는 `WindowDock.csproj`의 버전을 올리고, 같은 버전의 `vX.Y.Z` 태그를 푸시하세요. Actions가 설치 파일을 빌드·검증하고 GitHub Releases에 게시합니다. 앱은 이 릴리스를 업데이트에 사용합니다.
