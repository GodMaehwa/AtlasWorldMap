# AtlasWorldMap

[English](README.md)

Path of Exile 2용 [GameHelper2](https://github.com/Gordin/GameHelper2) 플러그인입니다. 아틀라스 지도의 위치 데이터를 기록하여 별도의 창 하나에 모두 보여줍니다.

게임은 아틀라스를 둘러볼 때마다 지도를 조금씩 불러오고, 아틀라스는 한 화면에 담기에는 너무 넓습니다. AtlasWorldMap은 한 번 둘러본 지도를 모두 기억하므로 아틀라스 전체를 한곳에서 볼 수 있습니다. 창은 오버레이가 아닌 일반 창이라서 다른 모니터에 둘 수 있습니다.

## 기능

- **실시간 지도 창:** 게임에서 아틀라스를 둘러보면 새 지도가 창에 추가됩니다.
- **현재 위치 점:** 게임 화면 가운데에 보이는 곳이 전체 지도의 어디인지 표시합니다.
- **지도 강조:** 찾는 지도에만 이름과 색을 표시합니다.
- **거쳐야 하는 맵 수:** 강조한 지도까지 몇 개의 맵을 거쳐야 하는지 표시합니다.
- **캐릭터별 저장:** 모은 지도는 다시 실행해도 남아 있습니다.
- **표시 옵션:** 이름, 콘텐츠, 연결선, 안개 속 지도, 완료한 지도 이름을 켜고 끌 수 있습니다.
- **Atlas `My groups` 연동:** [Atlas](https://github.com/yokkenUA/Atlas) 플러그인의 `ContentGroups` 규칙(`ContentName`, `id:`, `name:`, `tag:`, `type:`, `stat:`, `recruit:`)과 일치하는 대상까지의 최단 경로를 표시합니다.
- **창 내부 `My groups` 패널:** 지도 창 왼쪽 상단의 접이식 패널에서 설정 창을 열지 않고도 그룹과 개별 항목을 바로 켜고 끌 수 있습니다.
- **증분 모드 검증:** 맵마다 경량 `ModSig` 서명을 기록하여 아틀라스 모드가 변경·추가·제거된 지도를 다시 화면에 불러올 때 자동으로 덮어씁니다.

## 필요 사항

- Windows x64
- GameHelper2 3.0.12 이상
- 선택: 같은 `Plugins` 폴더에 설치된 [Atlas](https://github.com/yokkenUA/Atlas) 플러그인. 콘텐츠 아이콘과 번역된 지도 이름에 이 플러그인의 파일을 사용합니다. 없으면 콘텐츠는 점으로, 이름은 게임이 제공하는 그대로 표시됩니다.

## 설치

1. GameHelper에서 **설정 → 플러그인 → Add from GitHub**를 엽니다.
2. `https://github.com/GodMaehwa/AtlasWorldMap`을 붙여넣고 **Add**를 누릅니다. 설치 방식을 물으면 **Use DLL**을 선택하세요.
3. 설치를 확인한 뒤 플러그인 목록에서 **AtlasWorldMap**을 켭니다.

이후 버전은 같은 화면의 **Check for updates**로 받을 수 있습니다. 설정과 모은 지도는 유지됩니다.

### 소스에서 빌드

GameHelper2 소스 코드와 .NET 10 SDK가 필요합니다. GameHelper2 최상위 폴더에서 실행하세요.

```powershell
git clone https://github.com/GodMaehwa/AtlasWorldMap.git Plugins\AtlasWorldMap
dotnet sln GameOverlay.sln add .\Plugins\AtlasWorldMap\AtlasWorldMap.csproj --solution-folder Plugins
dotnet build GameOverlay.sln -c Release
```

`GameHelper\bin\Release\net10.0-windows\win-x64\`의 `Launcher.exe`를 실행한 뒤, 플러그인 설정에서 **AtlasWorldMap**을 켜세요.

## 사용법

1. 게임에서 아틀라스를 엽니다. **창 표시**가 켜져 있으면 지도 창은 자동으로 열립니다.
2. 기록할 구역을 둘러봅니다. 몇 초 안에 지도 창에 나타납니다.
3. 창을 원하는 곳으로 옮깁니다. 위치와 크기는 저장됩니다.

### 지도 창 조작

| 입력 | 동작 |
| --- | --- |
| 마우스 휠 | 확대/축소 |
| 드래그 | 지도 이동 |
| 더블클릭 | 현재 위치 따라가기 |
| 우클릭 | 전체 보기 |

강조한 지도가 없을 때는 충분히 확대해야 이름과 콘텐츠가 보입니다.

### 설정

| 설정 | 설명 |
| --- | --- |
| 창 표시 | 지도 창을 열거나 닫습니다. |
| 지도 이름 | 지도 이름을 표시합니다. |
| 콘텐츠 | 각 지도의 콘텐츠를 표시합니다. |
| 연결선 | 지도 사이의 연결선을 표시합니다. |
| 안개 속 지도 | 아직 안개에 가려진 지도도 표시합니다. |
| 완료한 지도 이름 숨기기 | 완료한 지도는 그대로 두고 이름만 숨깁니다. |
| 강조할 지도 | 강조할 지도나 콘텐츠의 이름입니다. 여러 개는 쉼표로 구분합니다. |
| 강조할 지도까지 거쳐야 하는 맵 수 표시 | 이름 옆에 숫자를 표시합니다(아래 참고). |
| My groups 경로 표시 (Atlas) | Atlas 설정의 `My groups` 규칙과 일치하는 미완료 대상까지의 경로를 표시합니다. |
| 기본 프리셋 포함 | 사용자 `My groups` 외에 잠긴 기본 프리셋 그룹도 함께 사용합니다. |
| 규칙당 최대 경로 수 (0 = 전체) | 규칙별로 표시할 가까운 경로의 최대 개수를 제한합니다(`0` = 제한 없음). |
| 모은 지도 비우기 | 현재 캐릭터의 모은 지도를 삭제합니다. 두 번 눌러야 삭제됩니다. |

지도를 강조하면 나머지 지도는 회색으로 바뀌고 이름이 사라집니다. 강조 대상이라도 이미 완료한 지도는 표시하지 않습니다.

강조한 지도 이름 옆의 숫자:

- `(0)`: 지금 입장 가능
- `(3)`: 먼저 다른 맵 3개를 거쳐야 함
- `(?)`: 지금까지 기록한 범위에서는 알려진 길이 없음

## 참고

- 둘러본 구역만 기록됩니다. 지도의 상태와 모드는 게임 화면에 해당 지도가 다시 렌더링될 때 재검증되어 갱신됩니다(대규모 모드 변경 시 아직 보지 않은 지도는 미확인 상태로 표시되며, 둘러보면 갱신됩니다).
- `My groups` 경로는 `Plugins\Atlas\config\settings.txt`(`ContentGroups`)와 Atlas의 `json\` 카탈로그(`maps.json`, `mapcontent.json`, `expeditionmods.json`, `conquerors.json`)를 읽으며 `ContentName`, `id:`, `name:`, `tag:`, `type:`, `stat:`, `recruit:` 규칙을 자동으로 지원합니다. 지도 창에서의 표시 전환은 Atlas 설정을 건드리지 않고 `AtlasWorldMap` 자체 설정에 저장됩니다.
- GameHelper2 3.0.12는 게임이 불러온 아틀라스 요소가 30,000개를 넘으면 지도 목록을 비웁니다. 오래 둘러보면 생길 수 있습니다. 새 지도가 더 나타나지 않으면 게임을 다시 시작한 뒤 이어서 둘러보세요. 모은 지도는 그대로 남아 있습니다.
- 현재 위치 점은 아틀라스가 열려 있을 때만 움직입니다.
- 모은 지도는 GameHelper 실행 폴더의 `Plugins\AtlasWorldMap\config\atlas_<캐릭터>.json`에 저장됩니다.
- 플러그인 문구는 영어, 한국어, 러시아어를 지원합니다. 다른 언어에서는 영어로 표시됩니다.

## 주의

비공식 프로젝트이며 Grinding Gear Games 및 카카오게임즈와 관련이 없습니다. 사용에 따른 책임은 사용자에게 있습니다.
