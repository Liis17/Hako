# MCP-сервер Windows

Parent: [[Index]]

## Назначение

Встроенный MCP-сервер открывает локальным ИИ-клиентам сборки лаунчера: просмотр, запуск и консоль игры, создание сборок,
установку модпаков и резервные копии. Он живёт в процессе лаунчера и вызывает те же координаторы и хранилища, что и UI,
поэтому второго писателя `instances.json` нет, а блокировки, проверки и очередь установки общие. По умолчанию выключен.

## Источники

| Файл | Значимый символ | Роль |
|------|-----------------|------|
| `windows/Hako.Core/Mcp/McpService.cs` | `McpService` | Включение, состояние, ошибки для UI, токен и JSON-конфиг клиента |
| `windows/Hako.Core/Mcp/McpHttpServer.cs` | `McpHttpServer` | HTTP на loopback: `Host`, `Origin`, токен, метод, тип и размер тела |
| `windows/Hako.Core/Mcp/McpProtocol.cs` | `McpProtocol` | JSON-RPC и версии протокола |
| `windows/Hako.Core/Mcp/McpTools.cs` | `McpTools`, `McpToolServices` | Описания инструментов, вызовы сервисов, операции копирования |
| `windows/Hako.Core/Mcp/GameConsoleReader.cs` | `GameConsoleReader` | Чтение журнала по смещению и скрытие токенов |
| `windows/Hako.Core/Mcp/McpTokenStore.cs` | `McpTokenStore` | Токен в `mcp-token.dat` |
| `windows/Hako/SettingsPage.Mcp.cs` | `SettingsPage` | Карточка в «Настройки → Основные» |
| `windows/Hako.Tests/McpTests.cs`, `McpTestContext.cs` | — | Проверки через настоящий HTTP на свободном порту и временных данных |

## Транспорт и протокол

- Адрес `http://127.0.0.1:47821/mcp`, Streamable HTTP без сессий и SSE: ответы `application/json`, GET и DELETE → 405,
  уведомления → 202, тело больше 1 МиБ → 413.
- `HttpListener` (HTTP.sys) слушает только 127.0.0.1 и не требует прав администратора. Чужой `Host` HTTP.sys отклоняет сам
  ответом 400; собственная проверка `Host` и `Origin` отвечает 403.
- Клиенты с `initialize` работают по ревизиям 2025-06-18 и 2025-11-25. Запросы ревизии 2026-07-28 определяются по версии
  в `_meta` или заголовке, для них проверяются обязательные заголовки и доступен `server/discover`.
- SDK MCP и ASP.NET не используются: сервер небольшой, а Release собирается с `PublishTrimmed`. JSON строится через
  `JsonNode`/`JsonDocument`, без сериализации типов.

## Доступ

- Каждый запрос требует `Authorization: Bearer <token>`. Токен — 32 случайных байта в base64url, хранится DPAPI-файлом
  `mcp-token.dat` в каталоге данных ([[Data/Persistence#Windows-клиент]]) и создаётся при первом включении. Перевыпуск
  действует со следующего запроса.
- Конфиг с токеном копируется с запретом истории и синхронизации буфера обмена.
- `read_game_console` скрывает токены Minecraft, в том числе разрезанные границей запрошенной части.

## Инструменты

- Чтение: `list_instances`, `get_instance`, `list_mods`, `list_resource_packs`, `list_worlds`, `read_game_console`,
  `list_minecraft_versions`, `list_fabric_loaders`, `list_loaders`, `search_modpacks`, `list_modpack_versions`, `get_operation`.
- Действия: `launch_instance`, `create_instance`, `install_modpack`, `backup_instance`, `backup_world`.
- `list_loaders` принимает `minecraft_version` и `loader` (fabric, forge, neoforge, quilt). `create_instance`
  также принимает vanilla. Пропущенная версия выбирается с приоритетом стабильных. У Forge в `loader_version` нет префикса игры.
  Сохраняется совместимость с `list_fabric_loaders`. Поле `architecture` есть только в Windows ([[App/MCP-macOS]]).
- Правила доступности запуска общие с кнопкой «Играть» (`PlayAvailability`). Удаления, остановки игры, восстановления и установки
  отдельных модов нет.
- Ошибка операции — результат с `isError: true` на языке лаунчера; ошибки аргументов — на английском.
- `settings` в `get_instance` — действующие значения запуска: для источника `global` это глобальные параметры.
- `minecraft_version` версии модпака равна `null`, если автор указал несколько версий игры: точная записана в архиве.
- Консоль читается из `minecraft/logs/hako-launch.log`. `reset` означает, что файл короче `offset`, и чтение начато сначала.
  Новый журнал длиннее прежнего `offset` так не распознаётся.

## Жизненный цикл

- Сервер запускается после очереди установки и восстановления игр, останавливается первым при закрытии окна.
- Выключение сервера и отключение клиента не прерывают начатые действия; закрытие лаунчера отменяет идущие вызовы и
  копирование, ждёт их и убирает `.partial`. Состояние операций копирования хранится только в памяти.
- Копирование держит content-lease сборки, поэтому самообновление его ждёт ([[App/Updates#Windows-клиент]]).
- Порт общий для обычного, dev- и изолированного запусков: второй экземпляр показывает ошибку занятого порта и продолжает работу.
- Правила каталога назначения — [[Data/Backups#Windows-клиент]].
