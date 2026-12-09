# Ginga

Ginga는 Windows와 macOS용 데스크톱 터미널입니다. 한 탭에서 여러 셸을 나눠 쓰고, 프로젝트별 터미널 배치를 저장하고, 빌드 로그를 검색할 수 있습니다. C#과 Avalonia로 만들었습니다.

## 다운로드 및 실행

[GitHub Releases](https://github.com/kmc0724/ginga/releases)에서 운영체제에 맞는 ZIP을 받으세요. 배포본에는 실행에 필요한 .NET 런타임이 포함되어 있습니다.

| 운영체제 | 다운로드 | 실행 방법 |
| --- | --- | --- |
| Windows x64 | [Windows ZIP](https://github.com/kmc0724/ginga/releases/download/1.0.0/Ginga-Release-Windows-x64.zip) | ZIP 전체를 한 폴더에 풀고 `Ginga.exe`를 실행합니다. CMD와 설치된 PowerShell을 열 수 있습니다. |
| macOS Apple Silicon | [macOS ZIP](https://github.com/kmc0724/ginga/releases/download/1.0.0/Ginga-Release-macOS-arm64.zip) | ZIP을 풀고 `Ginga.app`을 엽니다. 기본 셸은 zsh입니다. |

## 사용법

- **탭과 분할** — `+`로 기본 셸을 열고 옆의 드롭다운에서 셸과 시작 폴더를 고릅니다. 분할 버튼으로 선택한 패널을 좌우 또는 상하로 나눕니다. 명령 팔레트에서 패널 확대와 읽기 전용 모드를 전환할 수 있습니다.
- **작업공간** — 새 탭 드롭다운의 **Workspaces…**에서 현재 배치를 이름으로 저장합니다. 저장한 작업공간을 열면 새 창에서 각 패널의 셸이 시작됩니다.
- **출력 검색** — 검색 창의 **Aa**로 대소문자를 구분하고, `.*`로 정규식을 사용합니다. **All panes**를 선택하면 현재 탭의 모든 패널을 검색합니다.
- **오류 위치 열기** — 빌드 오류 줄의 텍스트를 선택하고 명령 팔레트에서 **Open source location in editor…**를 실행합니다. 설치된 VS Code, Cursor, Neovim 중 하나를 골라 해당 파일의 줄로 이동할 수 있습니다.
- **명령 단위 탐색** — 셸이 명령 경계를 보내면 명령 팔레트에서 이전·다음 명령으로 이동하거나 마지막 명령의 출력만 복사할 수 있습니다.
- **복사와 붙여넣기** — 일반 셸 화면에서 텍스트를 선택한 뒤 우클릭하면 복사하고, 선택 없이 우클릭하면 붙여넣습니다.
- **화면 설정** — 설정의 **Application theme**에서 Galaxy, Graphite, Midnight를 고를 수 있습니다. 상태 줄은 활성 셸과 터미널 크기를 표시합니다.

### 기본 단축키

| 동작 | Windows | macOS |
| --- | --- | --- |
| 새 탭 | `Ctrl+Shift+T` | `⌘T` |
| 현재 폴더에서 새 탭 | `Ctrl+Shift+N` | `⌘N` |
| 출력 검색 | `Ctrl+Shift+F` | `⌘F` |
| 명령 팔레트 | `Ctrl+Shift+P` | `⌘P` |
| 다음 패널로 이동 | `Ctrl+Shift+F6` | `F6` |

## 소스에서 실행

.NET 10 SDK를 설치한 뒤 저장소 최상위 폴더에서 실행합니다.

```sh
dotnet run --project Ginga.csproj
```
