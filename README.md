# GUtv_backend_dotnet

Серверная часть системы бронирования оборудования студии **ГУтв** (**GUtv booker**, `https://gutvbooker.ru`): GraphQL API, база данных PostgreSQL и встроенный Telegram-бот.

## Экосистема GUTV Booker

| Проект | Назначение | Адрес |
| --- | --- | --- |
| [**GUtv_backend_dotnet**](https://github.com/s1ash-cmd/GUtv_backend_dotnet) *(текущий)* | GraphQL API, PostgreSQL и Telegram-бот | `https://gutvbooker.ru/graphql` |
| [**gutv_booker_ui**](https://github.com/s1ash-cmd/gutv_booker_ui) | Веб-интерфейс бронирования техники | `https://gutvbooker.ru` |
| [**gutv_booker_event**](https://github.com/s1ash-cmd/gutv_booker_event) | Отдельный портал заявок на съёмку мероприятий и выездов | `https://event.gutvbooker.ru` |
| [**gutv-server-dashboard**](https://github.com/s1ash-cmd/gutv-server-dashboard) | Приватный дашборд мониторинга сервера и бэкапов | `https://dashboard.gutvbooker.ru` |

## Основные возможности

- **Каталог и учёт техники:** модели по категориям и уровням доступа (`User`, `Osnova`, `Ronin`, `Admin`), учёт конкретных инвентарных номеров, загрузка фотографий.
- **Корзина и бронирования:** серверная корзина, явный выбор конкретных экземпляров техники, история изменений, календарь занятости и сводка для администраторов.
- **Аккаунты и сессии:** регистрация, роли, многоустройственные сессии, загрузка аватаров и сброс пароля с подтверждением администратора в Telegram.
- **Объявления и обратная связь:** рассылка объявлений (в том числе с фото) в Telegram и система обращений пользователей с ответами и вложениями.
- **Встроенный Telegram-бот:** привязка аккаунта, просмотр своих броней, уведомления и модерация заявок администраторами прямо из чата.

## Стек

- **.NET 10** / ASP.NET Core
- **HotChocolate** (GraphQL)
- **PostgreSQL** + Entity Framework Core
- **Telegram.Bot**, **ImageSharp** / **Magick.NET** (WebP), **xUnit**

## Структура

```text
├── Program.cs          # Точка входа, конфигурация и HTTP-эндпоинты (/graphql, /health, медиа)
├── Data/ & Migrations/ # Контекст и миграции EF Core
├── Models/             # Сущности и модели API
├── GraphQL/            # Запросы, мутации и схема HotChocolate
├── Services/           # Бизнес-логика, авторизация, хранилища фото и Telegram-бот
└── tests/              # Автотесты (см. tests/README.md)
```

## Локальный запуск

Требуются **.NET 10 SDK** и **PostgreSQL**.

1. Задайте обязательные настройки через `dotnet user-secrets` или переменные окружения:
   - `ConnectionStrings__DefaultConnection` — строка подключения к отдельной dev-БД PostgreSQL (миграции применяются автоматически при старте);
   - `Jwt__Key`, `Jwt__Issuer`, `Jwt__Audience` — параметры JWT;
   - `BotConfiguration__BotToken` (и `BotConfiguration__Enabled=false`, если бот локально не нужен);
   - вне `Development` также обязателен `Cors__AllowedOrigins__0`.
2. Запустите сервер:
   ```bash
   dotnet run
   ```
   Локальный адрес: `http://localhost:5143` (GraphQL + Nitro IDE на `/graphql`, проверка состояния на `/health`).

## Проверки и деплой

```bash
dotnet test
# Полный прогон с интеграционными тестами PostgreSQL:
GUTV_SESSION_TEST_POSTGRES="Host=127.0.0.1;Port=5432;Database=postgres;Username=postgres;Password=postgres" dotnet test
```

- **CI/CD:** GitHub Actions прогоняет тесты на PR/push и при пуше в `master` собирает и выкладывает сервис на сервер (`gutv-backend.service`) с проверкой `/health` и автоматическим откатом.
- **Примечание:** при обновлении GraphQL-контракта сначала выкладывается бэкенд, затем `gutv_booker_ui`. Медиафайлы (`avatars`, `equipment-photos`, `announcement-photos`) хранятся вне каталога релиза и резервируются вместе с БД.

## Лицензия

[GNU GPL v3](LICENSE.txt).
