# Power Query M-код для Chef-Mix (ysell1731 → Shop.pbix)

## Что делать в Power BI Desktop

1. Открыть **Shop.pbix** → **Главная → Преобразовать данные** (Power Query Editor)
2. Добавить 2 новых staging-запроса (не загружаются в модель)
3. Обновить Append в `bh orders_items` и `bh orders_refunds`

---

## Запрос 1: `_cm_orders_items` (staging, Enable Load = OFF)

**Новый запрос → Пустой запрос → вставить код:**

```m
let
    Source = MySQL.Database(
        "89.58.52.209",
        "ysell1731",
        [
            Query =
                "SELECT " &
                "  oi.id, " &
                "  oi.order_id, " &
                "  o.purchase_date, " &
                "  oi.item_type, " &
                "  oi.sku, " &
                "  oi.qty, " &
                "  oi.qty_returned, " &
                "  p.purchase_price, " &
                "  p.ext_id AS product_ext_id, " &
                "  (oi.qty * p.purchase_price) AS `Товарная себестоимость` " &
                "FROM orders_items oi " &
                "JOIN orders o ON oi.order_id = o.id " &
                "JOIN products p ON oi.p_id = p.id " &
                "WHERE o.order_source = 'shop' " &
                "  AND oi.item_type <> 'from_set'"
        ]
    ),
    #"Changed Types" = Table.TransformColumnTypes(Source, {
        {"id",                       Int64.Type},
        {"order_id",                 Int64.Type},
        {"purchase_date",            type datetime},
        {"item_type",                type text},
        {"sku",                      type text},
        {"qty",                      Int64.Type},
        {"qty_returned",             Int64.Type},
        {"purchase_price",           type number},
        {"product_ext_id",           type text},
        {"Товарная себестоимость",   type number}
    })
in
    #"Changed Types"
```

> Правой кнопкой по запросу → **Enable Load → снять галочку**

---

## Запрос 2: `_cm_orders_refunds` (staging, Enable Load = OFF)

```m
let
    Source = MySQL.Database(
        "89.58.52.209",
        "ysell1731",
        [
            Query =
                "SELECT " &
                "  r.id, " &
                "  r.order_id, " &
                "  r.sku, " &
                "  r.qty, " &
                "  r.refund_sum, " &
                "  r.refund_date " &
                "FROM orders_refunds r " &
                "JOIN orders o ON r.order_id = o.id " &
                "WHERE o.order_source = 'shop'"
        ]
    ),
    #"Changed Types" = Table.TransformColumnTypes(Source, {
        {"id",          Int64.Type},
        {"order_id",    Int64.Type},
        {"sku",         type text},
        {"qty",         Int64.Type},
        {"refund_sum",  type number},
        {"refund_date", type datetime}
    })
in
    #"Changed Types"
```

---

## Шаг 3: Append к `bh orders_items`

Открыть Advanced Editor запроса **`bh orders_items`** и в конец (перед `in <ИмяПоследнегоШага>`) добавить:

```m
    #"Appended Chef-Mix" = Table.Combine({#"<ИмяПоследнегоШага>", _cm_orders_items})
```

и заменить `in` строку на:

```m
in
    #"Appended Chef-Mix"
```

> ⚠️ Проверить, что все столбцы у `_cm_orders_items` совпадают по именам со столбцами в `bh orders_items`.  
> Обязательно: `item_type`, `sku`, `Товарная себестоимость`, `purchase_date`.

---

## Шаг 4: Append к `bh orders_refunds`

Аналогично для запроса **`bh orders_refunds`**:

```m
    #"Appended Chef-Mix Refunds" = Table.Combine({#"<ИмяПоследнегоШага>", _cm_orders_refunds})
in
    #"Appended Chef-Mix Refunds"
```

> Проверить совпадение: `qty`, `refund_sum`.

---

## Данные для подключения

| Параметр | Значение |
|----------|----------|
| Сервер | `89.58.52.209` |
| База | `ysell1731` |
| Пользователь | `analitic` |
| Пароль | `XwZ43p*ioy677eRt` |

---

## Что ожидать после Refresh

- В `bh orders_items` появится ~463 новых строки (заказы Chef-Mix 2024-07 → 2026-06)
- В `bh orders_refunds` — ~5+ записей возвратов
- Выручка в отчёте вырастет на **~16 280 EUR**
- Фильтр `NOT status_description IN {"status 8"}` автоматически исключит 3 проблемных заказа

---

## Если продукты не распознаются в `bh products`

Chef-Mix SKU имеют суффикс `-CM` (пример: `p-1731-214-CM`).  
Если в `bh products` нет этих ext_id, добавить staging-запрос продуктов и сделать Append к `bh products`:

```sql
SELECT id, ext_id, product_num, title, purchase_price, seller_price, shop_price
FROM products
WHERE id IN (
    SELECT DISTINCT p_id FROM orders_items oi
    JOIN orders o ON oi.order_id = o.id
    WHERE o.order_source = 'shop'
)
```
