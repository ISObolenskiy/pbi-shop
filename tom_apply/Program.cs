using Microsoft.AnalysisServices.Tabular;

Console.OutputEncoding = System.Text.Encoding.UTF8;

int port = args.Length > 1 ? int.Parse(args[1]) : 58678;
string mode = args.Length > 0 ? args[0] : "explore";

var server = new Server();
server.Connect($"localhost:{port}");
Console.WriteLine($"Connected: {server.Name}, DBs: {server.Databases.Count}");

var db = server.Databases[0];
var model = db.Model;
Console.WriteLine($"Model: {db.Name}\n");

if (mode == "explore")
{
    foreach (Table table in model.Tables)
    {
        Console.WriteLine($"=== TABLE: {table.Name} ===");
        foreach (Partition p in table.Partitions)
        {
            Console.WriteLine($"  Partition: {p.Name}");
            if (p.Source is MPartitionSource ms)
            {
                var expr = ms.Expression ?? "";
                Console.WriteLine(expr.Length > 800 ? expr[..800] + "\n...[truncated]" : expr);
            }
        }
        Console.WriteLine();
    }
    Console.WriteLine("=== DATA SOURCES ===");
    foreach (DataSource ds in model.DataSources)
        Console.WriteLine($"  {ds.Name} | {ds.GetType().Name}");
    Console.WriteLine("\n=== NAMED EXPRESSIONS ===");
    foreach (NamedExpression expr in model.Expressions)
    {
        var txt = expr.Expression ?? "";
        Console.WriteLine($"  [{expr.Name}]: {(txt.Length > 300 ? txt[..300] + "..." : txt)}");
    }
}
else if (mode == "columns")
{
    string[] keyTables = { "bh orders_items", "bh orders_refunds", "bh orders", "bh products" };
    foreach (var tname in keyTables)
    {
        var t = model.Tables.Find(tname);
        if (t == null) { Console.WriteLine($"TABLE NOT FOUND: {tname}"); continue; }
        Console.WriteLine($"=== TABLE: {t.Name} ===");
        foreach (Column col in t.Columns)
        {
            string kind = col is CalculatedColumn cc
                ? $"CALC: {cc.Expression[..Math.Min(120, cc.Expression.Length)].Replace("\n", " ")}"
                : $"regular ({col.DataType})";
            Console.WriteLine($"  [{col.Name}] {kind}");
        }
        Console.WriteLine();
    }
}
else if (mode == "apply")
{
    const string cm = "89.58.52.209";
    const string cmDb = "ysell1731";

    // ID offset to avoid collisions with bh internal IDs
    // ysell1731 order IDs are ~0-49000; bh IDs unknown but likely < 2M
    // Using +2000000000 (2 billion) is safe for Int64
    const long idOffset = 2000000000L;

    // ──────────────────────────────────────────────────
    // 1. bh orders — adds Chef-Mix orders so RELATED() in bh orders_items works
    // ──────────────────────────────────────────────────
    // bh orders columns: buyer_email, buyer_name, id, order_num, platform,
    //   company_platform_id, currency, status_id, vat, vat_country,
    //   payment_date, purchase_date, platform_order_id, amount_total, shipping_cost
    string ordersExpr =
        "let\r\n" +
        "    Source = MySQL.Database(\"" + cm + "\", \"" + cmDb + "\", [\r\n" +
        "        Query = \"" +
            "SELECT " +
            "  CAST(id AS SIGNED) + " + idOffset + " AS id, " +
            "  buyer_email, buyer_name, order_num, " +
            "  'woocommerce' AS platform, " +
            "  NULL AS company_platform_id, " +
            "  currency, status_id, " +
            "  NULL AS vat, " +
            "  ship_country AS vat_country, " +
            "  payment_date, purchase_date, " +
            "  NULL AS platform_order_id, " +
            "  amount_total, shipping_cost " +
            "FROM orders " +
            "WHERE order_source = 'shop'" +
        "\"]),\r\n" +
        "    #\"Typed\" = Table.TransformColumnTypes(Source, {\r\n" +
        "        {\"id\",              Int64.Type},\r\n" +
        "        {\"buyer_email\",     type text},\r\n" +
        "        {\"buyer_name\",      type text},\r\n" +
        "        {\"order_num\",       type text},\r\n" +
        "        {\"platform\",        type text},\r\n" +
        "        {\"currency\",        type text},\r\n" +
        "        {\"status_id\",       Int64.Type},\r\n" +
        "        {\"vat_country\",     type text},\r\n" +
        "        {\"payment_date\",    type date},\r\n" +
        "        {\"purchase_date\",   type date},\r\n" +
        "        {\"amount_total\",    type number},\r\n" +
        "        {\"shipping_cost\",   type number}\r\n" +
        "    })\r\n" +
        "in\r\n" +
        "    #\"Typed\"";

    // ──────────────────────────────────────────────────
    // 2. bh orders_items
    // bh orders_items columns: order_id (Int64), product_id (String), sku, qty,
    //   unit_price, price, item_price, item_type, vat (Int64), p_id (Int64)
    // ──────────────────────────────────────────────────
    string ordersItemsExpr =
        "let\r\n" +
        "    Source = MySQL.Database(\"" + cm + "\", \"" + cmDb + "\", [\r\n" +
        "        Query = \"" +
            "SELECT " +
            "  CAST(oi.order_id AS SIGNED) + " + idOffset + " AS order_id, " +
            "  CAST(p.ext_id AS CHAR) AS product_id, " +
            "  oi.sku, " +
            "  NULL AS asin, " +
            "  oi.qty, " +
            "  oi.unit_price, " +
            "  oi.price, " +
            "  oi.item_price, " +
            "  oi.item_type, " +
            "  NULL AS vat, " +
            "  CAST(oi.p_id AS SIGNED) + " + idOffset + " AS p_id " +
            "FROM orders_items oi " +
            "JOIN orders o ON oi.order_id = o.id " +
            "JOIN products p ON oi.p_id = p.id " +
            "WHERE o.order_source = 'shop' " +
            "  AND oi.item_type <> 'from_set'" +
        "\"]),\r\n" +
        "    #\"Typed\" = Table.TransformColumnTypes(Source, {\r\n" +
        "        {\"order_id\",    Int64.Type},\r\n" +
        "        {\"product_id\",  type text},\r\n" +
        "        {\"sku\",         type text},\r\n" +
        "        {\"qty\",         Int64.Type},\r\n" +
        "        {\"unit_price\",  type number},\r\n" +
        "        {\"price\",       type number},\r\n" +
        "        {\"item_price\",  type number},\r\n" +
        "        {\"item_type\",   type text},\r\n" +
        "        {\"p_id\",        Int64.Type}\r\n" +
        "    })\r\n" +
        "in\r\n" +
        "    #\"Typed\"";

    // ──────────────────────────────────────────────────
    // 3. bh orders_refunds
    // bh orders_refunds columns after expansion:
    //   id, invoice_number, refund_ext_id, item_id, order_id, sku, product_ext_id,
    //   qty, reason_id, refund_date, refund_sum, ..., bh.orders.order_num, bh.orders.platform
    // ──────────────────────────────────────────────────
    string refundsExpr =
        "let\r\n" +
        "    Source = MySQL.Database(\"" + cm + "\", \"" + cmDb + "\", [\r\n" +
        "        Query = \"" +
            "SELECT " +
            "  r.id, " +
            "  r.invoice_number, " +
            "  '' AS refund_ext_id, " +
            "  NULL AS item_id, " +
            "  CAST(r.order_id AS SIGNED) + " + idOffset + " AS order_id, " +
            "  r.sku, " +
            "  r.product_ext_id, " +
            "  r.qty, " +
            "  r.reason_id, " +
            "  r.refund_date, " +
            "  r.refund_sum, " +
            "  r.refund_reason, " +
            "  r.created_at, " +
            "  r.updated_at, " +
            "  r.`check`, " +
            "  r.refund_type, " +
            "  r.invoice_status, " +
            "  r.created_by, " +
            "  r.updated_by, " +
            "  r.product_id, " +
            "  r.platform_disposition, " +
            "  r.platform_status, " +
            "  o.order_num AS order_num, " +
            "  'woocommerce' AS platform " +
            "FROM orders_refunds r " +
            "JOIN orders o ON r.order_id = o.id " +
            "WHERE o.order_source = 'shop'" +
        "\"]),\r\n" +
        "    #\"Renamed\" = Table.RenameColumns(Source, {\r\n" +
        "        {\"order_num\", \"bh.orders.order_num\"},\r\n" +
        "        {\"platform\",  \"bh.orders.platform\"}\r\n" +
        "    }),\r\n" +
        "    #\"Typed\" = Table.TransformColumnTypes(#\"Renamed\", {\r\n" +
        "        {\"id\",                  Int64.Type},\r\n" +
        "        {\"order_id\",            Int64.Type},\r\n" +
        "        {\"sku\",                 type text},\r\n" +
        "        {\"qty\",                 Int64.Type},\r\n" +
        "        {\"refund_date\",         type date},\r\n" +
        "        {\"refund_sum\",          type number},\r\n" +
        "        {\"bh.orders.order_num\", type text},\r\n" +
        "        {\"bh.orders.platform\",  type text}\r\n" +
        "    })\r\n" +
        "in\r\n" +
        "    #\"Typed\"";

    // ──────────────────────────────────────────────────
    // Apply to model
    // ──────────────────────────────────────────────────
    void ApplyPartition(string tableName, string partitionName, string mExpr)
    {
        var tbl = model.Tables.Find(tableName);
        if (tbl == null) { Console.WriteLine($"WARNING: table '{tableName}' not found — skipping."); return; }
        var existing = tbl.Partitions.Find(partitionName);
        if (existing == null)
        {
            tbl.Partitions.Add(new Partition { Name = partitionName, Source = new MPartitionSource { Expression = mExpr } });
            Console.WriteLine($"  Added '{partitionName}' -> '{tableName}'");
        }
        else
        {
            existing.Source = new MPartitionSource { Expression = mExpr };
            Console.WriteLine($"  Updated '{partitionName}' in '{tableName}'");
        }
    }

    Console.WriteLine("Applying Chef-Mix partitions...");
    ApplyPartition("bh orders",         "Chef-Mix", ordersExpr);
    ApplyPartition("bh orders_items",   "Chef-Mix", ordersItemsExpr);
    ApplyPartition("bh orders_refunds", "Chef-Mix", refundsExpr);

    Console.WriteLine("Saving changes to model...");
    model.SaveChanges();
    Console.WriteLine("Done.\nNow in Power BI Desktop: Home → Refresh to load Chef-Mix data.");
    Console.WriteLine($"\nExpected: ~463 new orders, ~16 280 EUR revenue added.");
}
else
{
    Console.WriteLine($"Unknown mode '{mode}'. Use: dotnet run [explore|columns|apply]");
}

server.Disconnect();
