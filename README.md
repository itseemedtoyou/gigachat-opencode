# GigaChat для OpenCode

[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![OpenCode](https://img.shields.io/badge/OpenCode-plugin-blueviolet.svg)](https://opencode.ai)
[![GigaChat](https://img.shields.io/badge/GigaChat-Sber-green.svg)](https://giga.chat)
[![Platform: Windows](https://img.shields.io/badge/platform-Windows-lightgrey.svg)](#быстрый-старт)
[![Release](https://img.shields.io/github/v/release/itseemedtoyou/gigachat-opencode?label=release)](https://github.com/itseemedtoyou/gigachat-opencode/releases)

**Плагин GigaChat (Sber) для OpenCode.** Проект с открытым исходным кодом (MIT). Весь код лежит в репозитории:
плагин `plugin/index.ts`, установщик `installer/Installer.cs` и скрипт сборки.
Можно читать, проверять, менять и распространять.

Готовый провайдер GigaChat для [OpenCode](https://opencode.ai): установщик
`.exe` просит ключ авторизации Sber, раскладывает плагин и настраивает
`opencode.json`. Ключ в программу не вшит — он спрашивается при запуске и
хранится только локально.

Подробная инструкция в TXT — [`docs/ГАЙД-ПО-УСТАНОВКЕ.txt`](docs/ГАЙД-ПО-УСТАНОВКЕ.txt).

## Быстрый старт

1. Скачайте `GigaChat-Setup.exe` (лежит в корне репозитория).
2. Запустите. Если Windows покажет SmartScreen, нажмите «Подробнее» →
   «Выполнить всё равно» (файл не подписан сертификатом). Откроется консольное
   окно, вставьте ключ авторизации GigaChat (Sber GigaChat Studio → «Ключи
   авторизации»), нажмите Enter.
3. Дождитесь «Готово» и закройте окно.
4. Перезапустите OpenCode (или выполните `/reload`).
5. В `/models` выберите **GigaChat**: `GigaChat-3-Ultra`, `GigaChat-3-Pro`,
   `GigaChat-3-Lightning`, `GigaChat-2-Max`, `GigaChat-2-Pro`, `GigaChat-2`,
   а для картинок — `GigaChat-2-Max-Image`.

Требования: Windows 10/11, установленный OpenCode. .NET Framework 4.x уже есть
в системе, отдельно ставить ничего не нужно.

## Что устанавливается

| Путь | Назначение |
| --- | --- |
| `%USERPROFILE%\.config\opencode\plugins\gigachat\index.ts` | плагин-мост OpenCode ↔ GigaChat |
| `%USERPROFILE%\.config\opencode\certs\russian-trusted-ca.pem` | корневые сертификаты для TLS GigaChat |
| `%USERPROFILE%\.config\opencode\gigachat.key` | ключ авторизации (только у вас) |
| `%USERPROFILE%\.config\opencode\opencode.json` | провайдер, модели и плагин |

Перед изменением `opencode.json` установщик делает резервную копию
`opencode.json.bak`. Остальные настройки, провайдеры и плагины сохраняются;
комментарии в JSON не сохраняются.

## Параметры

```text
GigaChat-Setup.exe                 установка, ключ спрашивается в окне
GigaChat-Setup.exe --no-validate   не проверять ключ по сети
GigaChat-Setup.exe --uninstall     удалить плагин, ключ и настройки провайдера
GigaChat-Setup.exe --config DIR    другой каталог opencode (для тестов)
```

Если ключ уже установлен, Enter оставляет его. Ключ можно передать и через
переменную `GIGACHAT_AUTH_KEY` — тогда окно ничего не спросит.

## Сборка из исходников

Нужен только Windows: компилятор .NET Framework уже лежит в системе.

```powershell
powershell -ExecutionPolicy Bypass -File installer\build.ps1
```

Результат: `GigaChat-Setup.exe` в корне репозитория (около 48 КБ). Внутрь вшиваются
`plugin/index.ts` и сертификаты из `installer/resources/`.

## Как это работает

GigaChat несовместим с OpenAI настолько, чтобы работать обычным
`openai-compatible` провайдером:

- ключ авторизации обменивается на OAuth-токен и продлевается до истечения
  30 минут;
- `tools` / `tool_calls` переводятся в legacy-формат
  `functions` / `function_call` / `functions_state_id` и обратно;
- текстовые результаты инструментов оборачиваются в JSON, как требует GigaChat;
- российский корневой сертификат подключается на каждый запрос, глобально TLS
  не меняется;
- HTTP 429 повторяется, при HTTP 401 токен сбрасывается и запрос повторяется.

Плагин поднимает локальный HTTP-сервер `127.0.0.1:47822`, который говорит на
OpenAI, а провайдер в `opencode.json` смотрит на него.

## Ограничения

- Индивидуальный аккаунт GigaChat держит один поток: OpenCode может слать
  служебные запросы (заголовки, компакция), поэтому случаются 429 — мост
  повторяет запрос дважды.
- Вызов инструментов — legacy, без параллельных вызовов; `strict` и
  `json_schema` не передаются.
- Изображения генерируются через `GigaChat-2-Max`, 3.x их не рисует. Плагин
  сохраняет JPEG в `%TEMP%\gigachat-images\` и показывает картинку в ответе
  инструмента.
- Только текст: входящие изображения в модель не отправляются.

## Удаление

```text
GigaChat-Setup.exe --uninstall
```

Удаляет файлы плагина и ключ, убирает провайдера и плагин из `opencode.json`.
Резервная копия `opencode.json.bak` остаётся.

## Безопасность

- В `.exe` и исходниках нет ключей и токенов.
- Ключ пишется только в `~/.config/opencode/gigachat.key` с правами вашей
  учётной записи.
- Проверка ключа идёт напрямую на `ngw.devices.sberbank.ru`; сертификат
  проверяется по вшитому российскому корневому сертификату.
- При `--no-validate` установщик не делает сетевых запросов.

## Лицензия

MIT, см. [LICENSE](LICENSE).

## Ключевые слова

GigaChat для OpenCode, плагин GigaChat, GigaChat Sber, GigaChat API, провайдер GigaChat, OpenCode plugin, OpenCode AI, нейросеть GigaChat, GigaChat 2 Max, GigaChat 3 Ultra, российская LLM, OpenAI-compatible, Sber AI, установщик Windows, TypeScript, Bun, opencode.json.
