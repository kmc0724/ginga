# Ginga

Ginga는 C#과 Avalonia로 만든 macOS·Windows용 터미널 앱입니다. macOS에서는 zsh를, Windows에서는 CMD와 설치된 PowerShell을 열 수 있습니다. 여러 셸을 탭과 분할 창에서 사용하고, 출력 기록을 검색하거나 복사할 수 있습니다.

## 실행

- **macOS Apple Silicon** — `Ginga-v1.1.0-macOS-arm64.zip`을 풀고 `Ginga.app`을 엽니다.
- **Windows x64** — `Ginga-v1.1.0-Windows-x64.zip` 전체를 한 폴더에 풀고 `Ginga.exe`를 실행합니다.

## 소스에서 실행

.NET 10 SDK를 설치한 뒤, `Ginga.csproj`가 들어 있는 폴더에서 실행합니다.

```sh
dotnet run --project Ginga.csproj
```

## 기본 조작

- **+**로 기본 셸 탭을 열고 옆의 드롭다운에서 셸과 시작 폴더를 고릅니다.
- 분할 아이콘으로 터미널을 좌우 또는 상하로 나누고 검색 아이콘으로 활성 터미널의 출력을 찾습니다.
- 상태 표시줄에서 현재 셸, 세션 상태, 인코딩과 터미널 크기를 확인합니다.
- 설정의 **Application theme**에서 Galaxy, Graphite, Midnight를 선택합니다.
- 텍스트를 선택하고 우클릭하면 복사합니다. 선택 없이 우클릭하면 붙여넣습니다.
