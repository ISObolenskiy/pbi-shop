# Shop.pbix — Power BI отчёт по продажам WooCommerce

Отчёт анализирует продажи интернет-магазина **Chef-Mix** (`chef-mix.com`) и смежных каналов.

## Источники данных

| Источник | Сервер | База | Канал |
|----------|--------|------|-------|
| BH (основной) | `194.36.145.26` | `bh` | WooCommerce (основной магазин) |
| ysell1731 (Chef-Mix) | `89.58.52.209` | `ysell1731` | Chef-Mix WooCommerce |
| Fulfillment DE | `fulfillment-de.ysell.pro` | `prep` | Склад Германия |
| Fulfillment PL | `fulfillment-pl.eu2.ysell.pro` | `fulfillment_pl` | Склад Польша |
| Lahnstein | `3737.eu43.ysell.pro` | `ysell3737` | Склад Ланштайн |
| Kodersdorf | `152.53.20.127` | `ysell3134` | Склад Кодерсдорф |

## Структура модели

```
bh orders          ← заказы (основной магазин + Chef-Mix партиция)
bh orders_items    ← позиции заказов (основной + Chef-Mix)
bh orders_refunds  ← возвраты (основной + Chef-Mix)
bh products        ← справочник продуктов (BH система)
bh order_status    ← справочник статусов
Календарь          ← таблица дат
```

## Chef-Mix интеграция (ysell1731)

Заказы Chef-Mix идентифицируются по `order_source = 'shop'` в базе ysell1731.

- **463 заказа** за период 2024-07 — настоящее время
- **~16 280 EUR** выручка
- SKU формат: `p-1731-XXX-CM`
- ID-смещение в модели: `+2 000 000 000` (для исключения конфликтов с BH ID)

## TOM-скрипт автоматизации

В папке [`tom_apply/`](tom_apply/) находится C# скрипт на базе Microsoft Analysis Services TOM API.

### Требования

- .NET 8 SDK
- Power BI Desktop открыт с файлом `Shop.pbix`
- Локальный SSAS (msmdsrv) должен быть запущен

### Использование

```bash
# Найти порт локального SSAS
netstat -ano | grep msmdsrv_pid

# Изучить текущую модель
dotnet run --project tom_apply explore

# Посмотреть столбцы ключевых таблиц
dotnet run --project tom_apply columns

# Применить Chef-Mix партиции (добавляет партиции в 3 таблицы)
dotnet run --project tom_apply apply
```

После выполнения `apply` — нажать **Обновить** в Power BI Desktop для загрузки данных.

### Что делает apply

Добавляет партицию `Chef-Mix` в три таблицы модели:

1. **`bh orders`** — заказы с `purchase_date`, `amount_total`, `shipping_cost`
2. **`bh orders_items`** — позиции с `order_id`, `sku`, `qty`, `item_type`
3. **`bh orders_refunds`** — возвраты с `qty`, `refund_sum`, `refund_date`

Все связи через `order_id` сохраняются, вычисляемые DAX-столбцы (`Дата заказа`, `Доставка`, `Картон`) работают автоматически.

## Файлы

| Файл | Описание |
|------|----------|
| `tom_apply/Program.cs` | TOM C# скрипт (explore / columns / apply) |
| `tom_apply/TomApply.csproj` | Проект .NET 8 с пакетом `Microsoft.AnalysisServices.NetCore.retail.amd64` |
| `ChefMix_PowerQuery.md` | Альтернативный способ: M-код для ручного добавления через Power Query |
