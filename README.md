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
bh products        ← справочник продуктов (BH система + Chef-Mix с суффиксом -CM)
bh products_items  ← SKU-алиасы продуктов (основной + Chef-Mix)
bh product_supplier← поставщик/себестоимость (основной + Chef-Mix purchase_price)
bh order_status    ← справочник статусов
Справочник компаний← компании, включая Chef-Mix
Календарь          ← таблица дат
```

## Chef-Mix интеграция (ysell1731)

Заказы Chef-Mix идентифицируются по `order_source = 'shop'` в базе ysell1731.

- **456 заказов** после загрузочного фильтра `payment_date >= 2024-01-01`
- **16 237.30 EUR** сумма `amount_total`
- **962 строки позиций**, **39 продуктов**
- SKU формат: `p-1731-XXX-CM`
- ID-смещение в модели: `+2 000 000 000` (для исключения конфликтов с BH ID)
- `manufacturer_id = 1460` связывает товары с существующим слайсером `Chef-Mix` в `bh product_manufacturer[Партнёрский продукт]`
- `company_platform_id = 1731` связывает заказы с компанией `Chef-Mix`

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

# Проверить orders.csv против BH/1731
dotnet run --project tom_apply dbcheck orders.csv

# Проверить orders.csv в открытой модели Power BI
dotnet run --project tom_apply checkcsv <port> orders.csv

# Проверить слайсеры/измерения Chef-Mix в открытой модели
dotnet run --project tom_apply validatechef <port>

# Проверить, остались ли загруженные транзакционные строки до 2024 года
dotnet run --project tom_apply periodcheck <port>

# Применить загрузочный фильтр 2024+ к транзакционным таблицам
dotnet run --project tom_apply applydatefilter2024 <port>

# Применить фильтр и обновить затронутые транзакционные таблицы
dotnet run --project tom_apply applydatefilter2024 <port> refresh

# Применить фильтр и обновить только справочник товаров / SKU-алиасы
dotnet run --project tom_apply applydatefilter2024 <port> refreshproducts

# Проверить размерность справочника товаров и товаров в факте
dotnet run --project tom_apply productcardinality <port>

# Применить Chef-Mix партиции
dotnet run --project tom_apply apply

# Загрузить только новые Chef-Mix партиции в открытой модели
dotnet run --project tom_apply refreshchef <port>

# Исправить распределение себестоимости многокомплектных заказов
# и Aquade-сервисов по товарным строкам
dotnet run --project tom_apply fixmultisetordercosts <port>
```

После выполнения `apply` — нажать **Обновить** в Power BI Desktop для загрузки данных.

### Что делает apply

Добавляет партицию `Chef-Mix` в семь таблиц модели:

1. **`bh orders`** — заказы с `purchase_date`, `amount_total`, `shipping_cost`
2. **`bh orders_items`** — позиции с `order_id`, `sku`, `qty`, `item_type`
3. **`bh orders_refunds`** — возвраты с `qty`, `refund_sum`, `refund_date`
4. **`bh products`** — товары Chef-Mix с `ext_id` вида `p-1731-XXX-CM`
5. **`bh products_items`** — SKU-алиасы для расчётов `Is_our`
6. **`bh product_supplier`** — синтетический поставщик `Chef-Mix` с `purchase_price`
7. **`Справочник компаний`** — строка компании `Chef-Mix`

Все связи через `order_id` сохраняются, вычисляемые DAX-столбцы (`Дата заказа`, `Доставка`, `Картон`) работают автоматически.
Слайсер `bh product_manufacturer[Партнёрский продукт] = Chef-Mix` видит новые записи через `bh products[manufacturer_id] = 1460`.

## Загрузочный фильтр 2024+

Чтобы снизить размер модели и нагрузку на визуалы, транзакционные таблицы режутся на этапе Power Query/TOM:

- `bh orders`, `bh orders_items`, Chef-Mix orders/items: `payment_date >= 2024-01-01`
- `bh orders_refunds`, Chef-Mix refunds: `refund_date >= 2024-01-01`
- `orders_services *`, `kodersdorf prep_orders_services`: `payment_date >= 2024-01-01` и `activity_date >= 2024-01-01`
- `orders_items_returned *`: `created_at >= UNIX_TIMESTAMP('2024-01-01 00:00:00')`
- `Orders_logs *`: связанный `orders.payment_date >= 2024-01-01`
- `bh products`, `bh products_items`: только товары, которые встречаются в WooCommerce-заказах с `payment_date >= 2024-01-01`
- Chef-Mix products/items: только товары, которые встречаются в Chef-Mix заказах с `payment_date >= 2024-01-01`

Справочники производителей, поставщиков и закупочные исторические данные не режутся этим фильтром, чтобы не ломать связи и расчёт себестоимости.

## Многокомплектные заказы и Aquade-сервисы

Команда `fixmultisetordercosts` обновляет модель открытого PBIX через TOM:

- распределяет стоимость одинаковых компонентов между комплектами одного заказа без задвоения;
- сохраняет полную себестоимость заказа, даже если состав отдельного сета заполнен не полностью;
- относит заказный Aquade-сервис только на товары с признаками ванны/джакузи;
- сохраняет правильные итоги как на уровне товара, так и на уровне заказа.

После успешного выполнения команды необходимо сохранить PBIX в Power BI Desktop (`Ctrl+S`).

## Файлы

| Файл | Описание |
|------|----------|
| `tom_apply/Program.cs` | TOM C# скрипт (explore / columns / dbcheck / checkcsv / validatechef / periodcheck / productcardinality / applydatefilter2024 / refreshchef / apply) |
| `tom_apply/TomApply.csproj` | Проект .NET 8 с пакетами TOM, ADOMD и MySqlConnector |
| `ChefMix_PowerQuery.md` | Альтернативный способ: M-код для ручного добавления через Power Query |
| `scripts/patch_orders_analysis_layout.js` | Патчит layout матрицы `Анализ по заказам`: заменяет `bh products[ext_id]` на `bh orders_items[product_id]` |
| `scripts/patch_orders_analysis_pbix.ps1` | Создаёт копию PBIX с исправленным layout после закрытия Power BI Desktop |
