# DocumentRecognition.IntegrationTests

Интеграционные e2e-тесты пайплайна распознавания: загружают изображение или PDF, прогоняют реальный OCR/layout-пайплайн и проверяют основную надпись, подписи, технические требования, коррекцию ориентации и layout-блоки.

## Фикстуры

Все изображения в `Fixtures/` синтетические. Они не сделаны из реальных чертежей и не содержат реальных обозначений, фамилий или организаций: используются вымышленные данные (`АБВГ.123456.001`, `Корпус`, `Сталь 45 ГОСТ 1050-2013`, `Петров`, `Иванов`, `Сидоров`, `Смирнов`, `Волков`, `ООО Пример`).

| Файл | Назначение |
|---|---|
| `ideal.png` | Идеальный чертёж детали A4 при 200 DPI: основная надпись, технические требования, дополнительные графы слева (две таблицы), верхняя дополнительная графа основной надписи, знак общей шероховатости `Ra 3,2` |
| `perspective.png` | Тот же чертёж с перспективным искажением |
| `rotated90.png` | Тот же чертёж, повёрнутый на 90° по часовой стрелке (проверка коррекции ориентации) |
| `ideal.pdf` | PDF-версия `ideal.png` (проверка ветки растеризации PDF) |

## Как перегенерировать

Фикстуры создаются скриптом [`scripts/generate-synthetic-drawings.py`](../../scripts/generate-synthetic-drawings.py):

```powershell
python scripts/generate-synthetic-drawings.py `
  --font "C:\path\to\GOST type A.TTF" `
  --output-dir src/DocumentRecognition.IntegrationTests/Fixtures
```

Требования к окружению:

- Python-пакеты: `Pillow`, `numpy`, `opencv-python`;
- шрифт ГОСТ 2.304 типа А (прямой). Путь можно передать через `--font` или переменную окружения `SYNTHETIC_DRAWING_FONT`; без неё используется системный `arial.ttf` как запасной вариант. Наклон для имитации чертёжного курсива создаётся программным skew-искажением текста;
- для стабильного OCR текст в фикстурах намеренно крупнее минимального.

## Запуск тестов

Перед запуском модели должны лежать в `src/Shared/OnnxModels` (см. `scripts/Get-OnnxModels.ps1`):

```powershell
dotnet test src/DocumentRecognition.IntegrationTests/DocumentRecognition.IntegrationTests.csproj
```

Тесты используют реальный DI-пайплайн `DocumentRecognitionService`; первый запуск дольше из-за инициализации ONNX-сессий.

## Состав тестов

- `IdealPng_RecognizesTitleBlockAndTechnicalRequirements` — поля штампа, подписи с датами, техтребования, DPI и регионы;
- `Rotated90Png_IsOrientationCorrected` — восстановление портретной ориентации и распознавание после поворота;
- `PerspectivePng_RecognizesCoreTitleBlockFields` — устойчивость ключевых полей штампа и техтребований к перспективе;
- `IdealPdf_RecognizesAtRequestedDpi` — распознавание PDF при DPI 200;
- `DetailDrawing_HasGeneralRoughnessAndAdditionalGraphsBoxes` — наличие layout-боксов `general_roughness` (правый верхний угол) и `additional_graphs_left` (полоса слева).
