# Koikatsu Maker MCP (`koikatsu-maker`)

> Language: [English](README.md) | **한국어**

`Koikatu.exe` 캐릭터 메이커(Character Maker)를 AI 에이전트(Claude Desktop, Cursor, Antigravity 등 MCP 클라이언트)에서 안전하게 조회·편집·프리뷰·신규 저장할 수 있게 해주는 로컬 **MCP(Model Context Protocol) stdio 서버 + BepInEx 5 브리지 플러그인 + Unity 5.6 `.zipmod` ModPacker**입니다. **Blender / Blender MCP와 연계**해 Unity 5.6 에디터 없이도 커스텀 얼굴·헤어·의상·액세서리를 제작해 게임으로 가져올 수 있습니다.

> **주의:** 이 저장소는 브리지 플러그인, Python MCP 서버, ModPacker 소스 코드만 포함합니다. 게임 본체(`Koikatu.exe`, `Assembly-CSharp.dll` 등), BepInEx, 모드, 캐릭터 카드는 포함되어 있지 않으며 사용자가 보유한 로컬 설치본이 필요합니다.

---

## 주요 특징 및 안전 설계

- **Blender ↔ Koikatsu 제작 파이프라인 (`modpacker/`):**
  - 기본 슬라이더와 기존 파츠 조합만으로는 원하는 얼굴 윤곽, 고유 헤어 실루엣, 전용 의상/장식을 정밀하게 만들기 어렵습니다.
  - `KoikatsuModPacker`(`net9.0`, `AssetsTools.NET`)가 Unity 5.6 `.unity3d` 번들에서 메시·UV·본 목록·바인드포즈·4-본 스킨 웨이트·`m_Shapes` 표정 블렌드셰이프를 JSON으로 추출합니다. **Blender**(수동 작업 또는 **Blender MCP**)에서 조형·모델링한 결과를 **Unity 5.6 에디터 없이** Sideloader `.zipmod`로 바로 재패킹합니다.
  - 이후 `koikatsu-maker` MCP가 Sideloader 영구 ID(`mod:<cat>:<guid>:<id>`)로 새 파츠를 검색·장착(`head_set`, `hair_set`, `clothes_set`, `accessory_add`)하고, 재질·슬라이더·오버레이를 다듬어 `render_preview(studio=True)`로 다각도·표정을 검증한 뒤 신규 PNG 카드로 저장합니다.
- **Opt-in 전용 세션 격리:** `KoikatsuMakerBridge.dll`은 `Koikatu.exe` 프로세스이면서 세션 환경 변수(`KOIKATSU_MAKER_MCP_SESSION_DIR`, `KOIKATSU_MAKER_MCP_SESSION_ID`)가 모두 설정된 경우에만 활성화됩니다. 일반 게임 실행이나 `CharaStudio.exe`에서는 완전히 휴면(dormant) 상태로 동작합니다.
- **네트워크 포트 미사용:** 루프백 HTTP 서버를 열지 않고 `%LOCALAPPDATA%\KoikatsuMakerMCP\sessions\<session_id>\` 아래의 원자적 요청/응답 파일만 사용합니다(동시 요청 1개 직렬화).
- **선택 플러그인 리플렉션 격리:** 필수 의존성은 `BepInEx 5`와 `KKAPI`뿐입니다. 나머지 선택 플러그인(KKABMX, KSOX, KCOX, MoreAccessories, MaterialEditor 등)은 컴파일 타임 참조 0건으로 격리되어 있어, 미설치 환경에서도 플러그인이 오류 없이 로드됩니다.
- **낙관적 동시성·롤백·격리 저장:**
  - 모든 편집 도구는 최신 `character_handle`과 `revision`을 검증하고, 수동 편집/카드 교체를 자동 감지합니다.
  - 편집마다 `edit_id`를 반환해 `revert_edit`으로 개별 취소하거나 `checkpoint_save` / `checkpoint_restore`로 묶음 복귀할 수 있습니다.
  - `card_save_new`는 `user_approved=true`를 요구하며 `UserData/chara/{female|male}/_maker_mcp/` 아래에 `FileMode.CreateNew`로 **신규 파일만 생성**합니다(기존 카드 덮어쓰기 불가).

---

## 아키텍처

```text
AI 에이전트 / MCP 클라이언트
  ├─ Blender MCP (선택) ──► Blender (얼굴 조형, 커스텀 헤어·의상·액세서리 제작)
  │                           ▲  JSON 추출 (메시, UV, 본, 웨이트, 블렌드셰이프)
  │                           ▼  Sideloader .zipmod 패킹 (Unity 5.6 에디터 불필요)
  │                         modpacker/KoikatsuModPacker (.NET 9, AssetsTools.NET)
  │                           └─► <GameRoot>/mods/*.zipmod
  │
  └─ koikatsu-maker MCP (stdio) ──► mcp_server/server.py (Python FastMCP)
       └─ %LOCALAPPDATA%\KoikatsuMakerMCP\sessions\<session_id>\ (원자적 JSON/PNG 파일)
            └─ bridge/KoikatsuMakerBridge.dll (BepInEx 5, net35, Unity 메인 스레드 코루틴)
                 └─ KKAPI / ChaControl / 선택 플러그인 리플렉션 어댑터
```

---

## 필요한 환경 및 플러그인 목록

### 1. 런타임 / 빌드 요구 사항

- **Windows** + **Koikatsu (`Koikatu.exe`)** 로컬 설치본
- **.NET SDK 9.0+** (`bridge/` `net35` 및 `modpacker/` `net9.0` 빌드용)
- **Python 3.11+** (`mcp==1.30.0`, `Pillow>=11.3,<13`)
- **Blender** *(선택 — 커스텀 3D 파츠 제작 및 Blender MCP 연계용, Blender 5.2에서 검증)*

### 2. 필수 BepInEx 플러그인

아래 2개는 브리지 빌드 및 실행에 **반드시 필요**합니다.

| 플러그인 | GUID / 파일 | 확인된 버전 | 역할 |
|---|---|---|---|
| **BepInEx 5** | `BepInEx/core/BepInEx.dll` | 5.4.23.x | Unity/Koikatu 모드 로더 프레임워크 |
| **Illusion Modding API (KKAPI)** | `marco.kkapi` (`BepInEx/plugins/KKAPI.dll`) | 1.48.1 | 메이커 진입/퇴장·카드 로드 훅 및 `MakerAPI` / `CharacterApi` / `AccessoriesApi` |

### 3. 선택 BepInEx 플러그인 (기능별 확장)

아래 플러그인은 **없어도 브리지가 정상 로드**됩니다. 설치된 항목만 `maker_status` / `character_state`의 `capabilities`에 활성화되며, 미설치 플러그인에 의존하는 도구 호출 시 이유와 함께 안전하게 거부됩니다.

| 플러그인 | GUID / 컨트롤러 타입 | 확인된 버전 | 활성화되는 MCP 기능 / 도구 |
|---|---|---|---|
| **BepisPlugins — ExtensibleSaveFormat** | `com.bepis.bepinex.extendedsave` | 21.1.x | `card_save_new` 저장 시 모든 플러그인 KKEx 확장 데이터 보존 |
| **BepisPlugins — Sideloader** | `com.bepis.bepinex.sideloader` | 21.1.x | **Blender 제작 `.zipmod` 장착에 필수** — `.zipmod` 파츠를 영구 ID(`mod:<cat>:<guid>:<id>`)로 검색·미리보기·장착 |
| **BepisPlugins — SliderUnlocker** | `com.bepis.bepinex.sliderunlocker` | — | `shape_set` / `face_shape_set`에서 `extended=true` 확장 슬라이더 범위 사용 (`[-1, 2]`와 플러그인 설정의 교집합) |
| **KKABMX (Advanced BonemodX)** | `KKABMX.Core` (`KKABMX.Core.BoneController`) | 5.4 | `bone_list`, `bone_edit` (세부 본 위치/회전/스케일/길이 조형) |
| **MoreAccessories** | `com.joan6694.illusionplugins.moreaccessories` | 2.0.21.x | 20개 초과 액세서리 슬롯 확장 (`accessory_add` / `accessory_duplicate`의 `allow_add_slot=true`) |
| **KoiSkinOverlayX (KSOX)** | `KSOX` (`KoiSkinOverlayX.KoiSkinOverlayController`) | 7.1.x | `overlay_set` (홍채/얼굴/눈썹/아이라인 커스텀 PNG 오버레이) |
| **KoiClothesOverlayX (KCOX)** | `KCOX` (`KoiClothesOverlayX.KoiClothesOverlayController`) | 7.1.x | `clothes_uv_export` (원본 텍스처 + 실제 메시 UV 가이드), `clothes_overlay_set` |
| **KK_MaterialEditor** | `com.deathweasel.bepinex.materialeditor` (`KK_Plugins.MaterialEditor.MaterialEditorCharaController`) | 5.0 | `material_list`, `material_set` (색상/플로트/텍스처), `accessory_shader_set` (안전 화이트리스트 셰이더 교체) |
| **Accessory Parents** | `Accessory_Parents.CharaEvent` | — | `accessory_group_create`, `accessory_group_transform` (동일 부착점 내 액세서리 그룹 일괄 변형) |
| **HairAccessoryCustomizer** | `KK_Plugins.HairAccessoryCustomizer+HairAccessoryController` | — | `hair_accessory_set` (헤어 액세서리 본체 머리색 동기화 및 광택 제어) |

> **참고:** 대부분의 선택 플러그인은 커뮤니티 표준 배포본(예: HF Patch)에 포함되어 있습니다. Blender + `KoikatsuModPacker` 워크플로를 쓰려면 **Sideloader**와 **ExtensibleSaveFormat**이 설치되어 있어야 합니다.

---

## 설치 및 실행 방법

### 1. 게임 루트 환경 변수 설정 (선택)

매번 `-GameRoot` 인자를 넘기지 않으려면 `KOIKATSU_GAME_ROOT` 환경 변수를 설정해 둘 수 있습니다.

```powershell
$env:KOIKATSU_GAME_ROOT = "C:\Path\To\Koikatsu"
```

### 2. C# 브리지 플러그인 빌드

```powershell
powershell -NoProfile -File bridge\build.ps1 -GameRoot "C:\Path\To\Koikatsu"
```

성공하면 `bridge\bin\Release\KoikatsuMakerBridge.dll`이 생성됩니다.

### 3. 브리지 설치 / 제거

전용 하위 폴더(`<GameRoot>\BepInEx\plugins\KoikatsuMakerBridge\KoikatsuMakerBridge.dll`)에만 복사합니다.

```powershell
# 설치 (미리 보기는 -WhatIf 추가)
powershell -NoProfile -File mcp_server\install_bridge.ps1 -GameRoot "C:\Path\To\Koikatsu"

# 완전 제거 (플러그인 하위 폴더 + 로컬 세션 폴더 삭제)
powershell -NoProfile -File mcp_server\uninstall_bridge.ps1 -GameRoot "C:\Path\To\Koikatsu"
```

### 4. Python 가상환경 구성

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r mcp_server\requirements.txt
```

### 5. 전용 Opt-in Maker 세션 실행

```powershell
powershell -NoProfile -File mcp_server\launch_session.ps1 -GameRoot "C:\Path\To\Koikatsu"
```

게임이 열리면 **캐릭터 메이커(Character Maker)** 화면에 진입합니다.

### 6. MCP 클라이언트 등록

사용 중인 MCP 클라이언트 설정에 아래 항목을 추가합니다(경로는 실제 경로로 변경). 커스텀 3D 파츠 제작까지 함께 하려면 같은 클라이언트에 **Blender MCP** 서버를 같이 등록해 두면 에이전트가 Blender와 Koikatsu Maker를 한 세션에서 연계할 수 있습니다.

```json
{
  "mcpServers": {
    "koikatsu-maker": {
      "command": "C:/Path/To/koikatsu-maker-mcp/.venv/Scripts/python.exe",
      "args": ["-B", "C:/Path/To/koikatsu-maker-mcp/mcp_server/server.py"]
    }
  }
}
```

---

## Blender / Blender MCP 연계 (`modpacker/`)

코이카츠의 바디 본 계층(`cf_j_*`), 다이나믹 본 물리, 의상 상태 전환, 얼굴 표정 블렌드셰이프 인덱스(`bo_head` `m_Shapes`)를 유지하면서 커스텀 캐릭터를 만드는 핵심 워크플로입니다.

1. **`KoikatsuModPacker` 빌드:**
   ```powershell
   dotnet build modpacker\KoikatsuModPacker.csproj -c Release
   ```
2. **코이카츠 `.unity3d` 템플릿 번들(또는 기존 `.zipmod`) 조회·추출:**
   ```powershell
   # 번들 내 AssetBundle 컨테이너, Mesh PathID, 정점/본/블렌드셰이프 수, Transform, Material, Texture 목록 조회
   modpacker\bin\Release\net9.0\KoikatsuModPacker.exe inspect "<GameRoot>\abdata\chara\bo_head_00.unity3d"

   # 정점 위치/법선/탄젠트/UV/서브메시/본 목록/바인드포즈/4-본 스킨 웨이트/블렌드셰이프를 JSON으로 추출
   modpacker\bin\Release\net9.0\KoikatsuModPacker.exe extract "<GameRoot>\abdata\chara\bo_head_00.unity3d" head_face.json cf_O_face
   ```
3. **Blender(수동 또는 Blender MCP)에서 조형·모델링:**
   - 좌표계 변환: Unity `(x, y, z)` ↔ Blender `(-x, -z, y)` (미터 단위).
   - 부위별 제작 모드:
     - **얼굴 정밀 조형 (`reshape`):** 정점 순서·UV·웨이트·`m_Shapes` 표정 채널 순서를 유지한 채 정점 위치와 표정 델타를 갱신합니다.
     - **커스텀 헤어·의상 (`replace-skinned`):** 완전 신규 토폴로지를 모델링하고 템플릿의 `bone_names` / `bindposes` 기준으로 4-본 스킨 웨이트를 전송(예: `mathutils.kdtree`)합니다.
     - **커스텀 강체 액세서리 (`replace-rigid`):** 신규 강체 메시 + 커스텀 RGBA 텍스처를 교체합니다.
     - **텍스처 단독 교체 (`texture-only`):** 메시를 건드리지 않고 속눈썹·컬러/디테일 마스크 등의 `Texture2D`(sRGB/Linear)만 교체합니다.
4. **Sideloader `.zipmod`로 패킹 (Unity 5.6 에디터 불필요):**
   ```powershell
   modpacker\bin\Release\net9.0\KoikatsuModPacker.exe pack spec.json
   ```
   `KoikatsuModPacker`가 `SHA256(guid|bundle|version)` 기반 고유 `CAB-<32hex>` ID로 Unity 5.6 LZ4 번들을 생성해 즉시 설치 가능한 Sideloader `.zipmod`(`manifest.xml`, `abdata/list/characustom/*.csv`, `abdata/chara/*.unity3d`, 썸네일 PNG)를 출력합니다.

   **`spec.json` 지원 기능:**
   - `Mode`: `reshape` | `replace-rigid` | `replace-skinned` | `texture-only`
   - `AdditionalMeshes`: 복수 메시 동시 패킹 (헤어 `hi`/`low` LOD, 의상 `Shift` 상태 메시 등)
   - `MaterialSlots`: 서브메시별 템플릿 Material 이름 또는 PathID 지정
   - `AdditionalTextures` / `AdditionalColors`: 다중 RGBA32 텍스처(`sRGB`/`Linear`) 및 템플릿 재질 색상 오버라이드
   - `ResetTransforms` / `ExpandSkinnedBounds`: 템플릿 프리팹 오프셋 초기화 및 스키닝 렌더러 컬링 바운드 확장
   - `blendshapes`: Unity 5.6 `m_Shapes` 다중 프레임 델타 읽기·쓰기
5. **`koikatsu-maker` MCP에서 장착·조정·검증·저장:**
   - 생성된 `.zipmod`를 `<GameRoot>\mods\`에 복사한 뒤 Maker 세션(`mcp_server\launch_session.ps1`)을 실행합니다.
   - `asset_search(source="mod")`로 영구 `mod:<cat>:<guid>:<orig_id>` ID를 확인합니다.
   - `head_set` / `hair_set` / `clothes_set` / `accessory_add`로 장착하고, 재질·슬라이더·오버레이를 다듬어 `render_preview(studio=True, expression=...)`로 다각도·표정을 확인한 뒤 `card_save_new(user_approved=True, reload_saved=True)`로 신규 카드를 저장합니다.

---

## 제공 도구 목록 (총 33개)

### 조회 · 프리뷰 · 세션 제어 (5개)
| 도구 | 설명 |
|---|---|
| `maker_status` | 브리지 연결 상태, 활성 핸들/리비전, 플러그인 `capabilities` 조회 |
| `character_state` | 현재 캐릭터/코디 메타데이터, 얼굴·체형 슬라이더, 헤어/의상/액세서리, 오버레이, 카메라 상태 조회 |
| `render_preview` | UI·기즈모 없는 PNG 캡처 (`view`: `face`, `body`, `eyes`, `hair`, `upper_body`, `skirt`, `accessory:<slot>`, `yaw`/`pitch`/`head_yaw`, `studio=true` 중립 배경·표정·시선·조명 임시 오버라이드) |
| `checkpoint_save` | 현재 세션 편집 이력 기반 복귀 지점 저장 (최대 8개) |
| `checkpoint_restore` | 저장한 체크포인트까지 후속 편집 역순 복귀 |

### 조형 · 얼굴 · 헤어 · 의상 (8개)
| 도구 | 설명 |
|---|---|
| `face_schema` | 52개 얼굴 슬라이더 영문 키 ↔ 일본어 원문 라벨, 얼굴 파츠/색상/스칼라 스키마 조회 |
| `face_shape_set` | 영문 키 기반 얼굴 슬라이더 일괄 편집 (`extended=true` 시 SliderUnlocker 범위 허용) |
| `face_detail_set` | 눈썹·홍채·하이라이트·아이라인·메이크업 파츠/색상/스칼라 일괄 편집 |
| `head_set` | 기본 헤드 베이스(`head_base`, 카테고리 100) 교체 — Blender로 조형한 헤드 `.zipmod` 장착에 사용 |
| `hair_set` | 앞/뒤/옆/바보털 파츠, 길이, 3단 그라데이션 색상 일괄 편집 |
| `clothes_set` | 현재 코디 의상 파츠(`top`, `bot`, `bra`, `shorts`, `gloves`, `panst`, `socks`, `shoes_inner/outer`, `sub_parts` a/b/c) 및 채널 색상/패턴 편집 |
| `shape_set` | 인덱스 기반 얼굴(52)/체형(44) 슬라이더 일괄 편집 |
| `coordinate_set` | 의상 코디 슬롯 전환 (`0=School01` .. `6=Casual`) |

### 본 · 오버레이 · 재질 (7개)
| 도구 | 설명 |
|---|---|
| `bone_list` | KKABMX 본 목록, 부모, 월드 좌표, 로컬 축, 기준 모디파이어 조회 |
| `bone_edit` | KKABMX 본 스케일/길이/위치/회전 일괄 편집 및 리셋 |
| `overlay_set` | KSOX 홍채·얼굴·눈썹·아이라인 PNG 오버레이 적용/해제 (최대 4 MB, 2048×2048) |
| `clothes_uv_export` | KCOX 의상 원본 텍스처(`DumpBaseTexture`) 및 실제 메시 UV 와이어프레임 가이드 추출 |
| `clothes_overlay_set` | KCOX 의상 투명 PNG 오버레이 적용/해제 |
| `material_list` | 의상·액세서리·헤어·캐릭터의 렌더러, 재질, 셰이더, `supports_main_tex`, 공유 렌더러 수 조회 |
| `material_set` | MaterialEditor 색상/플로트/텍스처 프로퍼티 편집 (공유 재질 보호 가드 포함) |

### 카탈로그 · 액세서리 킷배싱 · 셰이더 (11개)
| 도구 | 설명 |
|---|---|
| `asset_search` | 로드된 기본/모드 파츠 검색 (영구 ID `base:<cat>:<id>`, `mod:<cat>:<guid>:<orig_id>` 반환) |
| `asset_preview` | 영구 `asset_id` 1~16개의 번호 매긴 썸네일 컨택트 시트 PNG 반환 |
| `accessory_add` | 액세서리 일괄 장착 (`allow_add_slot=true` 시 MoreAccessories로 20슬롯 초과 확장) |
| `accessory_duplicate` | 액세서리 복제 (좌우 대칭 `mirror=true` 및 `_L`/`_R` 부착점 자동 치환 지원) |
| `accessory_transform` | 액세서리 부착점/위치/회전/비균일 XYZ 스케일/색상 일괄 수정 |
| `accessory_remove` | 액세서리 슬롯 일괄 제거 |
| `accessory_snap_to_surface` | 대상 메시(`hair`, `face`, 의상 슬롯 등) 표면 레이캐스트 접점/법선 계산 및 선택적 자동 밀착 |
| `accessory_group_create` | Accessory Parents 동일 부착점 그룹 생성 |
| `accessory_group_transform` | 그룹 피벗 기준 이동/회전/균일 배율 일괄 변형 |
| `hair_accessory_set` | HairAccessoryCustomizer 머리색 동기화 및 광택 토글 |
| `accessory_shader_set` | 비공유 액세서리 재질의 안전 화이트리스트 셰이더 전환 (`Shader Forge/main_item`, `main_opaque`, `main_alpha`) |

### 취소 · 저장 (2개)
| 도구 | 설명 |
|---|---|
| `revert_edit` | 편집 시 반환된 `edit_id` 단위로 독립 취소 |
| `card_save_new` | `UserData/chara/{female\|male}/_maker_mcp/`에 신규 PNG 카드 격리 저장 (`user_approved=true` 필수, 선택적 `reload_saved=true`) |

---

## 유틸리티 및 오프라인 테스트

게임 실행 없이 stdio 프로토콜과 스키마/세션 로직을 검증하는 오프라인 목·단위 테스트가 포함되어 있습니다.

```powershell
# stdio 프로토콜 목 테스트 (K1~K5)
.\.venv\Scripts\python.exe -B mcp_server\test_k1_mock.py
.\.venv\Scripts\python.exe -B mcp_server\test_k2_mock.py
.\.venv\Scripts\python.exe -B mcp_server\test_k3_mock.py
.\.venv\Scripts\python.exe -B mcp_server\test_k4_mock.py
.\.venv\Scripts\python.exe -B mcp_server\test_k5_mock.py

# 단위 테스트 (K8~K10)
.\.venv\Scripts\python.exe -B -m unittest discover -s mcp_server -p "test_k*.py"

# ModPacker 블렌드셰이프 왕복 테스트 (UnityPy + 로컬 bo_head_00.unity3d 필요)
python modpacker\check_blendshapes.py modpacker\bin\Release\net9.0\KoikatsuModPacker.exe "<GameRoot>\abdata\chara\bo_head_00.unity3d"

# 순수 Python 캐릭터 카드 검사 / KKEx 비교기
.\.venv\Scripts\python.exe -B mcp_server\inspect_card.py --compare <원본.png> <저장본.png>

# 라이브 세션 CLI 상태/캡처 프로브
.\.venv\Scripts\python.exe -B mcp_server\probe_cli.py status
```

---

## 라이선스

[MIT License](LICENSE)
