using Microsoft.AnalysisServices.Tabular;
using Microsoft.AnalysisServices.AdomdClient;
using Microsoft.VisualBasic.FileIO;
using MySqlConnector;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

Console.OutputEncoding = System.Text.Encoding.UTF8;

string mode = args.Length > 0 ? args[0] : "explore";
int port = args.Length > 1 && int.TryParse(args[1], out var parsedPort) ? parsedPort : 58678;

static (List<string> OrderNums, List<long> PlatformOrderIds, List<long> YsellOrderIds, decimal Amount) ReadCsvOrders(string csvPath)
{
    if (!File.Exists(csvPath))
        throw new FileNotFoundException($"CSV not found: {csvPath}", csvPath);

    var orderNums = new List<string>();
    var platformOrderIds = new List<long>();
    var ysellOrderIds = new List<long>();
    decimal csvAmount = 0m;

    using var parser = new TextFieldParser(csvPath);
    parser.TextFieldType = FieldType.Delimited;
    parser.SetDelimiters(",");
    parser.HasFieldsEnclosedInQuotes = true;

    string[]? headers = parser.ReadFields();
    if (headers == null)
        return (orderNums, platformOrderIds, ysellOrderIds, csvAmount);

    int orderIdx = Array.FindIndex(headers, h => h.Equals("Order", StringComparison.OrdinalIgnoreCase));
    int platformOrderIdIdx = Array.FindIndex(headers, h => h.Equals("Platform Order ID", StringComparison.OrdinalIgnoreCase));
    int amountIdx = Array.FindIndex(headers, h => h.Equals("Amount", StringComparison.OrdinalIgnoreCase));

    while (!parser.EndOfData)
    {
        string[]? fields = parser.ReadFields();
        if (fields == null) continue;

        if (orderIdx >= 0 && orderIdx < fields.Length)
        {
            var orderNum = fields[orderIdx].Trim();
            if (orderNum.Length > 0)
            {
                orderNums.Add(orderNum);
                var tail = orderNum.Split('-').LastOrDefault();
                if (long.TryParse(tail, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ysellId))
                    ysellOrderIds.Add(ysellId);
            }
        }

        if (platformOrderIdIdx >= 0 && platformOrderIdIdx < fields.Length &&
            long.TryParse(fields[platformOrderIdIdx].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var platformOrderId))
        {
            platformOrderIds.Add(platformOrderId);
        }

        if (amountIdx >= 0 && amountIdx < fields.Length &&
            decimal.TryParse(fields[amountIdx].Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
        {
            csvAmount += amount;
        }
    }

    return (orderNums, platformOrderIds, ysellOrderIds, csvAmount);
}

static Dictionary<string, string> LoadCodexTomlMcpEnv(string serverName)
{
    var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");
    var text = File.ReadAllText(path);
    var sectionPattern = @"(?ms)^\[mcp_servers\." + Regex.Escape(serverName) + @"\.env\]\s*(?<body>.*?)(?=^\[|\z)";
    var section = Regex.Match(text, sectionPattern);
    if (!section.Success)
        throw new InvalidOperationException($"MCP env section not found: {serverName}");

    var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (Match m in Regex.Matches(section.Groups["body"].Value, @"(?m)^\s*(?<key>[A-Za-z0-9_]+)\s*=\s*[""'](?<value>.*?)[""']\s*$"))
        env[m.Groups["key"].Value] = m.Groups["value"].Value;
    return env;
}

static Dictionary<string, string> LoadClaudeMcpEnv(string serverName)
{
    var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");
    using var doc = JsonDocument.Parse(File.ReadAllText(path));
    var root = doc.RootElement;

    if (!root.TryGetProperty("mcpServers", out var servers) || !servers.TryGetProperty(serverName, out var server))
        throw new InvalidOperationException($"Claude MCP server not found: {serverName}");
    if (!server.TryGetProperty("env", out var envElement))
        throw new InvalidOperationException($"Claude MCP env not found: {serverName}");

    var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var prop in envElement.EnumerateObject())
        env[prop.Name] = prop.Value.GetString() ?? "";
    return env;
}

static string BuildMySqlConnectionString(Dictionary<string, string> env)
{
    var builder = new MySqlConnectionStringBuilder
    {
        Server = env.GetValueOrDefault("MYSQL_HOST"),
        Port = uint.TryParse(env.GetValueOrDefault("MYSQL_PORT"), out var portValue) ? portValue : 3306,
        Database = env.GetValueOrDefault("MYSQL_DATABASE") ?? env.GetValueOrDefault("MYSQL_DB"),
        UserID = env.GetValueOrDefault("MYSQL_USER"),
        Password = env.GetValueOrDefault("MYSQL_PASSWORD") ?? env.GetValueOrDefault("MYSQL_PASS"),
        ConnectionTimeout = 15,
        DefaultCommandTimeout = 60,
        SslMode = MySqlSslMode.None
    };
    return builder.ConnectionString;
}

static string AddParams<T>(MySqlCommand cmd, IEnumerable<T> values, string prefix)
{
    var names = new List<string>();
    int i = 0;
    foreach (var value in values.Distinct())
    {
        var name = $"@{prefix}{i++}";
        cmd.Parameters.AddWithValue(name, value);
        names.Add(name);
    }
    return names.Count == 0 ? "NULL" : string.Join(", ", names);
}

static string DbValue(object value) => value == DBNull.Value ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

static void PrintDaxResult(int port, string title, string dax, int maxRows = 100)
{
    Console.WriteLine($"=== {title} ===");
    using var conn = new AdomdConnection($"Data Source=localhost:{port}");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = dax;
    using var reader = cmd.ExecuteReader();

    int row = 0;
    while (reader.Read() && row < maxRows)
    {
        var values = new List<string>();
        for (int i = 0; i < reader.FieldCount; i++)
            values.Add($"{reader.GetName(i)}={reader.GetValue(i)}");
        Console.WriteLine(string.Join(" | ", values));
        row++;
    }
    if (row == 0)
        Console.WriteLine("(no rows)");
}

static bool TryDax(int port, string title, string dax, int maxRows = 1)
{
    var started = DateTime.Now;
    try
    {
        using var conn = new AdomdConnection($"Data Source=localhost:{port}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = dax;
        using var reader = cmd.ExecuteReader();

        int row = 0;
        while (reader.Read() && row < maxRows)
            row++;

        Console.WriteLine($"OK   {title} ({(DateTime.Now - started).TotalSeconds:0.0}s, rows-read={row})");
        return true;
    }
    catch (Exception ex)
    {
        var message = ex.Message.ReplaceLineEndings(" ");
        if (message.Length > 240)
            message = message[..240] + "...";
        Console.WriteLine($"FAIL {title} ({(DateTime.Now - started).TotalSeconds:0.0}s): {message}");
        return false;
    }
}

static bool ReplaceIfContains(ref string text, string oldValue, string newValue)
{
    if (!text.Contains(oldValue, StringComparison.Ordinal))
        return false;

    text = text.Replace(oldValue, newValue, StringComparison.Ordinal);
    return true;
}

static bool ApplyDateFilter2024ToExpression(string tableName, string partitionName, ref string expr)
{
    const string cutoffDateTime = "2024-01-01 00:00:00";
    bool changed = false;

    if (tableName == "bh orders" && partitionName == "bh orders")
    {
        if (!expr.Contains($"payment_date >= '{cutoffDateTime}'", StringComparison.Ordinal))
        {
            changed |= ReplaceIfContains(
                ref expr,
                """WHERE platform = ""woocommerce""#(lf)""",
                """WHERE platform = ""woocommerce"" AND payment_date >= '2024-01-01 00:00:00'#(lf)""");
        }
    }

    if (tableName == "bh orders_items" && partitionName == "bh orders_items")
    {
        if (!expr.Contains($"orders.payment_date >= '{cutoffDateTime}'", StringComparison.Ordinal))
        {
            changed |= ReplaceIfContains(
                ref expr,
                """WHERE platform = ""woocommerce""#(lf)#(lf)""",
                """WHERE orders.platform = ""woocommerce"" AND orders.payment_date >= '2024-01-01 00:00:00'#(lf)#(lf)""");
            changed |= ReplaceIfContains(
                ref expr,
                """WHERE platform = ""woocommerce""#(lf)""",
                """WHERE orders.platform = ""woocommerce"" AND orders.payment_date >= '2024-01-01 00:00:00'#(lf)""");
        }
    }

    if (tableName == "bh orders_refunds" && partitionName == "bh orders_refunds")
    {
        const string oldRefundFilter = """Table.SelectRows(#"Измененный тип", each ([bh.orders.platform] = "woocommerce"))""";
        const string newRefundFilter = """Table.SelectRows(#"Измененный тип", each ([bh.orders.platform] = "woocommerce") and [refund_date] >= #date(2024, 1, 1))""";
        changed |= ReplaceIfContains(ref expr, oldRefundFilter, newRefundFilter);
    }

    if (tableName == "bh products" && partitionName == "bh products")
    {
        const string productFilter =
            " WHERE id IN (SELECT DISTINCT oi.p_id FROM orders_items oi JOIN orders o ON oi.order_id = o.id WHERE o.platform = \"\"woocommerce\"\" AND o.payment_date >= '2024-01-01 00:00:00' AND oi.p_id IS NOT NULL)";
        changed |= ReplaceIfContains(
            ref expr,
            "FROM products\"])",
            "FROM products" + productFilter + "\"])");
    }

    if (tableName == "bh products_items" && partitionName == "bh products_items")
    {
        const string productItemsFilter =
            " AND product_id IN (SELECT DISTINCT oi.p_id FROM orders_items oi JOIN orders o ON oi.order_id = o.id WHERE o.platform = \"\"woocommerce\"\" AND o.payment_date >= '2024-01-01 00:00:00' AND oi.p_id IS NOT NULL)";
        changed |= ReplaceIfContains(
            ref expr,
            "WHERE platform = \"\"woocommerce\"\"\"])",
            "WHERE platform = \"\"woocommerce\"\"" + productItemsFilter + "\"])");
    }

    if (partitionName == "Chef-Mix")
    {
        if (tableName == "bh orders" && !expr.Contains($"payment_date >= '{cutoffDateTime}'", StringComparison.Ordinal))
        {
            changed |= ReplaceIfContains(
                ref expr,
                "FROM orders WHERE order_source = 'shop'",
                "FROM orders WHERE order_source = 'shop' AND payment_date >= '2024-01-01 00:00:00'");
        }

        if (tableName == "bh orders_items" && !expr.Contains($"o.payment_date >= '{cutoffDateTime}'", StringComparison.Ordinal))
        {
            changed |= ReplaceIfContains(
                ref expr,
                "WHERE o.order_source = 'shop'   AND oi.item_type <> 'from_set'",
                "WHERE o.order_source = 'shop'   AND o.payment_date >= '2024-01-01 00:00:00'   AND oi.item_type <> 'from_set'");
        }

        if (tableName == "bh orders_refunds" && !expr.Contains($"r.refund_date >= '{cutoffDateTime}'", StringComparison.Ordinal))
        {
            changed |= ReplaceIfContains(
                ref expr,
                "WHERE o.order_source = 'shop'",
                "WHERE o.order_source = 'shop' AND r.refund_date >= '2024-01-01 00:00:00'");
        }

        if ((tableName == "bh products" || tableName == "bh products_items") &&
            !expr.Contains($"o.payment_date >= '{cutoffDateTime}'", StringComparison.Ordinal))
        {
            changed |= ReplaceIfContains(
                ref expr,
                "WHERE o.order_source = 'shop'     AND oi.item_type <> 'from_set'",
                "WHERE o.order_source = 'shop'     AND o.payment_date >= '2024-01-01 00:00:00'     AND oi.item_type <> 'from_set'");
        }
    }

    const string oldOrderPlatformFilter = """payment_date >= '2024-01-01 00:00:00' #(lf)    AND JSON_EXTRACT(order_options, '$.""client-platform""') = ""woocommerce"" or#(lf)JSON_EXTRACT(order_options, '$.""client-platform""') = ""ysell""";
    const string newOrderPlatformFilter = "payment_date >= '2024-01-01 00:00:00' #(lf)    AND (JSON_EXTRACT(order_options, '$.\"\"client-platform\"\"') = \"\"woocommerce\"\" OR#(lf)    JSON_EXTRACT(order_options, '$.\"\"client-platform\"\"') = \"\"ysell\"\")";
    changed |= ReplaceIfContains(ref expr, oldOrderPlatformFilter, newOrderPlatformFilter);

    const string oldServicePlatformFilter = """o.payment_date >= '2024-01-01' #(lf)    AND o.order_options->'$.""client-platform""' = ""woocommerce"" or#(lf)o.order_options->'$.""client-platform""' = ""ysell""";
    const string newServicePlatformFilter = "o.payment_date >= '2024-01-01' #(lf)    AND (o.order_options->'$.\"\"client-platform\"\"' = \"\"woocommerce\"\" OR#(lf)    o.order_options->'$.\"\"client-platform\"\"' = \"\"ysell\"\")";
    changed |= ReplaceIfContains(ref expr, oldServicePlatformFilter, newServicePlatformFilter);

    changed |= ReplaceIfContains(ref expr, "= \"\"ysell\"\")\"\"#(lf)", "= \"\"ysell\"\")#(lf)");

    if ((tableName.StartsWith("orders_services ", StringComparison.Ordinal) || tableName == "kodersdorf prep_orders_services") &&
        !expr.Contains("pos.activity_date >= '2024-01-01'", StringComparison.Ordinal))
    {
        changed |= ReplaceIfContains(
            ref expr,
            "o.payment_date >= '2024-01-01' #(lf)    AND (",
            "o.payment_date >= '2024-01-01' #(lf)    AND pos.activity_date >= '2024-01-01' #(lf)    AND (");
    }

    if (tableName.StartsWith("orders_items_returned ", StringComparison.Ordinal) &&
        !expr.Contains($"created_at >= UNIX_TIMESTAMP('{cutoffDateTime}')", StringComparison.Ordinal))
    {
        changed |= ReplaceIfContains(
            ref expr,
            """WHERE orders_items_returned.condition = ""New""#(lf)""",
            """WHERE orders_items_returned.condition = ""New""#(lf)AND orders_items_returned.created_at >= UNIX_TIMESTAMP('2024-01-01 00:00:00')#(lf)""");
    }

    if (tableName.StartsWith("Orders_logs ", StringComparison.Ordinal) &&
        !expr.Contains($"orders.payment_date >= '{cutoffDateTime}'", StringComparison.Ordinal))
    {
        changed |= ReplaceIfContains(
            ref expr,
            """WHERE orders_logs.log_title = ""Reshipment"" AND orders.platform = ""woocommerce""",
            "WHERE orders_logs.log_title = \"\"Reshipment\"\" AND orders.platform = \"\"woocommerce\"\" AND orders.payment_date >= '2024-01-01 00:00:00'");
    }

    changed |= ReplaceIfContains(ref expr, "= \"\"ysell\"\")\"\"\"]", "= \"\"ysell\"\")\"]");
    changed |= ReplaceIfContains(ref expr, "orders.payment_date >= '2024-01-01 00:00:00'\"\"\"]", "orders.payment_date >= '2024-01-01 00:00:00'\"]");

    return changed;
}

static bool AddYsellShopToExpression(string tableName, string partitionName, ref string expr)
{
    // The Shop report's site orders are primarily WooCommerce, but a portion
    // is recorded by BH as platform = 'ysell' (including o-1-* order numbers).
    // Do not touch Chef-Mix partitions: they already represent a separate source.
    if (partitionName == "Chef-Mix")
        return false;

    bool changed = false;
    if (tableName is "bh orders" or "bh orders_items" or "bh products" or "bh products_items" or "Customers" or "Invoice_refund shop")
    {
        changed |= ReplaceIfContains(ref expr,
            "platform = \"\"woocommerce\"\"",
            "platform IN (\"\"woocommerce\"\", \"\"ysell\"\")");
        changed |= ReplaceIfContains(ref expr,
            "orders.platform = \"\"woocommerce\"\"",
            "orders.platform IN (\"\"woocommerce\"\", \"\"ysell\"\")");
        changed |= ReplaceIfContains(ref expr,
            "o.platform = \"\"woocommerce\"\"",
            "o.platform IN (\"\"woocommerce\"\", \"\"ysell\"\")");
    }

    if (tableName == "Customers")
    {
        changed |= ReplaceIfContains(ref expr,
            """WHERE platform IN (""woocommerce"", ""ysell"")""",
            """WHERE platform IN (""woocommerce"", ""ysell"") AND buyer_email IS NOT NULL AND buyer_email <> ''""");
    }

    if (tableName == "bh orders_refunds")
    {
        changed |= ReplaceIfContains(ref expr,
            "([bh.orders.platform] = \"woocommerce\")",
            "List.Contains({\"woocommerce\", \"ysell\"}, [bh.orders.platform])");
    }

    return changed;
}

if (mode == "dbcheck")
{
    string csvPath = args.Length > 1 ? args[1] : "orders.csv";
    var csv = ReadCsvOrders(csvPath);

    Console.WriteLine($"CSV rows: {csv.OrderNums.Count}");
    Console.WriteLine($"CSV amount: {csv.Amount.ToString(CultureInfo.InvariantCulture)}");

    var bhEnv = LoadCodexTomlMcpEnv("mysql_bh");
    using (var bhConn = new MySqlConnection(BuildMySqlConnectionString(bhEnv)))
    {
        bhConn.Open();
        using var cmd = bhConn.CreateCommand();
        var orderNumParams = AddParams(cmd, csv.OrderNums, "orderNum");
        var platformIdParams = AddParams(cmd, csv.PlatformOrderIds, "platformId");
        var ysellIdParams = AddParams(cmd, csv.YsellOrderIds, "ysellId");
        cmd.CommandText =
            "SELECT " +
            "  COUNT(*) AS matched_rows, " +
            "  COALESCE(SUM(order_num IN (" + orderNumParams + ")), 0) AS by_order_num, " +
            "  COALESCE(SUM(platform_order_id IN (" + platformIdParams + ")), 0) AS by_platform_order_id, " +
            "  COALESCE(SUM(id IN (" + ysellIdParams + ")), 0) AS by_raw_id, " +
            "  COALESCE(SUM(amount_total), 0) AS matched_amount, " +
            "  MIN(payment_date) AS min_payment_date, " +
            "  MAX(payment_date) AS max_payment_date " +
            "FROM orders " +
            "WHERE platform = 'woocommerce' AND (" +
            "  order_num IN (" + orderNumParams + ") " +
            "  OR platform_order_id IN (" + platformIdParams + ") " +
            "  OR id IN (" + ysellIdParams + ")" +
            ")";

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            Console.WriteLine("BH matched_rows: " + DbValue(reader["matched_rows"]));
            Console.WriteLine("BH by_order_num: " + DbValue(reader["by_order_num"]));
            Console.WriteLine("BH by_platform_order_id: " + DbValue(reader["by_platform_order_id"]));
            Console.WriteLine("BH by_raw_id: " + DbValue(reader["by_raw_id"]));
            Console.WriteLine("BH matched_amount: " + DbValue(reader["matched_amount"]));
            Console.WriteLine("BH min_payment_date: " + DbValue(reader["min_payment_date"]));
            Console.WriteLine("BH max_payment_date: " + DbValue(reader["max_payment_date"]));
        }
    }

    string productExtIdsCsv = "";
    var ysellEnv = LoadClaudeMcpEnv("mysql-ysell1731");
    using (var ysellConn = new MySqlConnection(BuildMySqlConnectionString(ysellEnv)))
    {
        ysellConn.Open();
        using var ordersCmd = ysellConn.CreateCommand();
        var ysellIdParams = AddParams(ordersCmd, csv.YsellOrderIds, "ysellId");
        ordersCmd.CommandText =
            "SELECT " +
            "  COUNT(*) AS matched_orders, " +
            "  SUM(order_source = 'shop') AS shop_orders, " +
            "  COUNT(DISTINCT status_id) AS status_count, " +
            "  GROUP_CONCAT(DISTINCT status_id ORDER BY status_id SEPARATOR ',') AS status_ids, " +
            "  COALESCE(SUM(amount_total), 0) AS amount_total, " +
            "  MIN(purchase_date) AS min_purchase_date, " +
            "  MAX(purchase_date) AS max_purchase_date, " +
            "  GROUP_CONCAT(DISTINCT order_source ORDER BY order_source SEPARATOR ',') AS order_sources " +
            "FROM orders " +
            "WHERE id IN (" + ysellIdParams + ")";

        using (var reader = ordersCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                Console.WriteLine("1731 matched_orders: " + DbValue(reader["matched_orders"]));
                Console.WriteLine("1731 shop_orders: " + DbValue(reader["shop_orders"]));
                Console.WriteLine("1731 status_count: " + DbValue(reader["status_count"]));
                Console.WriteLine("1731 status_ids: " + DbValue(reader["status_ids"]));
                Console.WriteLine("1731 amount_total: " + DbValue(reader["amount_total"]));
                Console.WriteLine("1731 min_purchase_date: " + DbValue(reader["min_purchase_date"]));
                Console.WriteLine("1731 max_purchase_date: " + DbValue(reader["max_purchase_date"]));
                Console.WriteLine("1731 order_sources: " + DbValue(reader["order_sources"]));
            }
        }

        using var allShopCmd = ysellConn.CreateCommand();
        allShopCmd.CommandText =
            "SELECT " +
            "  COUNT(*) AS all_shop_orders, " +
            "  COALESCE(SUM(amount_total), 0) AS all_shop_amount, " +
            "  MIN(purchase_date) AS all_shop_min_purchase_date, " +
            "  MAX(purchase_date) AS all_shop_max_purchase_date " +
            "FROM orders " +
            "WHERE order_source = 'shop'";
        using (var reader = allShopCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                Console.WriteLine("1731 all_shop_orders: " + DbValue(reader["all_shop_orders"]));
                Console.WriteLine("1731 all_shop_amount: " + DbValue(reader["all_shop_amount"]));
                Console.WriteLine("1731 all_shop_min_purchase_date: " + DbValue(reader["all_shop_min_purchase_date"]));
                Console.WriteLine("1731 all_shop_max_purchase_date: " + DbValue(reader["all_shop_max_purchase_date"]));
            }
        }

        using var allShopItemsCmd = ysellConn.CreateCommand();
        allShopItemsCmd.CommandText =
            "SELECT " +
            "  COUNT(*) AS all_shop_item_rows, " +
            "  COUNT(DISTINCT oi.order_id) AS all_shop_orders_with_items, " +
            "  COUNT(DISTINCT oi.p_id) AS all_shop_distinct_products, " +
            "  COALESCE(SUM(oi.qty), 0) AS all_shop_qty " +
            "FROM orders_items oi " +
            "JOIN orders o ON o.id = oi.order_id " +
            "WHERE o.order_source = 'shop' " +
            "  AND oi.item_type <> 'from_set'";
        using (var reader = allShopItemsCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                Console.WriteLine("1731 all_shop_item_rows: " + DbValue(reader["all_shop_item_rows"]));
                Console.WriteLine("1731 all_shop_orders_with_items: " + DbValue(reader["all_shop_orders_with_items"]));
                Console.WriteLine("1731 all_shop_distinct_products: " + DbValue(reader["all_shop_distinct_products"]));
                Console.WriteLine("1731 all_shop_qty: " + DbValue(reader["all_shop_qty"]));
            }
        }

        using var allShopRefundsCmd = ysellConn.CreateCommand();
        allShopRefundsCmd.CommandText =
            "SELECT " +
            "  COUNT(*) AS all_shop_refund_rows, " +
            "  COUNT(DISTINCT r.order_id) AS all_shop_refund_orders, " +
            "  COALESCE(SUM(r.qty), 0) AS all_shop_refund_qty, " +
            "  COALESCE(SUM(r.refund_sum), 0) AS all_shop_refund_sum " +
            "FROM orders_refunds r " +
            "JOIN orders o ON o.id = r.order_id " +
            "WHERE o.order_source = 'shop'";
        using (var reader = allShopRefundsCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                Console.WriteLine("1731 all_shop_refund_rows: " + DbValue(reader["all_shop_refund_rows"]));
                Console.WriteLine("1731 all_shop_refund_orders: " + DbValue(reader["all_shop_refund_orders"]));
                Console.WriteLine("1731 all_shop_refund_qty: " + DbValue(reader["all_shop_refund_qty"]));
                Console.WriteLine("1731 all_shop_refund_sum: " + DbValue(reader["all_shop_refund_sum"]));
            }
        }

        using var schemaCmd = ysellConn.CreateCommand();
        schemaCmd.CommandText =
            "SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY COLUMN_NAME SEPARATOR ',') AS product_columns " +
            "FROM INFORMATION_SCHEMA.COLUMNS " +
            "WHERE TABLE_SCHEMA = DATABASE() " +
            "  AND TABLE_NAME = 'products' " +
            "  AND COLUMN_NAME IN ('id','ext_id','weight','product_image','responsible_user_id','purchase_price')";
        using (var reader = schemaCmd.ExecuteReader())
        {
            if (reader.Read())
                Console.WriteLine("1731 product_columns_present: " + DbValue(reader["product_columns"]));
        }

        using var itemsCmd = ysellConn.CreateCommand();
        var itemYsellIdParams = AddParams(itemsCmd, csv.YsellOrderIds, "itemYsellId");
        itemsCmd.CommandText =
            "SELECT " +
            "  COUNT(*) AS item_rows, " +
            "  COUNT(DISTINCT oi.order_id) AS orders_with_items, " +
            "  COALESCE(SUM(oi.qty), 0) AS qty_total " +
            "FROM orders_items oi " +
            "WHERE oi.order_id IN (" + itemYsellIdParams + ")";
        using (var reader = itemsCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                Console.WriteLine("1731 item_rows: " + DbValue(reader["item_rows"]));
                Console.WriteLine("1731 orders_with_items: " + DbValue(reader["orders_with_items"]));
                Console.WriteLine("1731 qty_total: " + DbValue(reader["qty_total"]));
            }
        }

        using var distinctProductsCmd = ysellConn.CreateCommand();
        var distinctProductYsellIdParams = AddParams(distinctProductsCmd, csv.YsellOrderIds, "distinctProductYsellId");
        distinctProductsCmd.CommandText =
            "SELECT " +
            "  COUNT(DISTINCT p.id) AS distinct_products, " +
            "  GROUP_CONCAT(DISTINCT CAST(p.ext_id AS CHAR) ORDER BY p.ext_id SEPARATOR ',') AS product_ext_ids " +
            "FROM orders_items oi " +
            "JOIN products p ON p.id = oi.p_id " +
            "WHERE oi.order_id IN (" + distinctProductYsellIdParams + ") " +
            "  AND oi.item_type <> 'from_set'";
        using (var reader = distinctProductsCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                Console.WriteLine("1731 distinct_products: " + DbValue(reader["distinct_products"]));
                productExtIdsCsv = DbValue(reader["product_ext_ids"]);
                Console.WriteLine("1731 product_ext_ids: " + productExtIdsCsv);
            }
        }

        using var productCmd = ysellConn.CreateCommand();
        var productYsellIdParams = AddParams(productCmd, csv.YsellOrderIds, "productYsellId");
        productCmd.Parameters.AddWithValue("@productExtId", "p-1731-212");
        productCmd.Parameters.AddWithValue("@productDbId", 212);
        productCmd.CommandText =
            "SELECT " +
            "  COUNT(DISTINCT oi.order_id) AS orders_with_product, " +
            "  COUNT(*) AS product_item_rows, " +
            "  COALESCE(SUM(oi.qty), 0) AS product_qty " +
            "FROM orders_items oi " +
            "JOIN products p ON p.id = oi.p_id " +
            "WHERE oi.order_id IN (" + productYsellIdParams + ") " +
            "  AND (p.id = @productDbId OR p.ext_id = @productExtId OR oi.sku = @productExtId OR oi.sku LIKE CONCAT(@productExtId, '%'))";
        using (var reader = productCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                Console.WriteLine("1731 p-1731-212 orders: " + DbValue(reader["orders_with_product"]));
                Console.WriteLine("1731 p-1731-212 item_rows: " + DbValue(reader["product_item_rows"]));
                Console.WriteLine("1731 p-1731-212 qty: " + DbValue(reader["product_qty"]));
            }
        }
    }

    var productExtIds = productExtIdsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (productExtIds.Length > 0)
    {
        using var bhProductConn = new MySqlConnection(BuildMySqlConnectionString(bhEnv));
        bhProductConn.Open();
        using var productMatchCmd = bhProductConn.CreateCommand();
        var productExtParams = AddParams(productMatchCmd, productExtIds, "bhProductExt");
        productMatchCmd.CommandText =
            "SELECT COUNT(DISTINCT ext_id) AS matching_product_ext_ids " +
            "FROM products " +
            "WHERE ext_id IN (" + productExtParams + ")";
        using var reader = productMatchCmd.ExecuteReader();
        if (reader.Read())
            Console.WriteLine("BH matching_product_ext_ids: " + DbValue(reader["matching_product_ext_ids"]));
    }

    return;
}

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
else if (mode == "checkcsv")
{
    string csvPath = args.Length > 2 ? args[2] : "orders.csv";
    if (!File.Exists(csvPath))
    {
        Console.WriteLine($"CSV not found: {csvPath}");
        server.Disconnect();
        return;
    }

    static string DaxString(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    var orderNums = new List<string>();
    var platformOrderIds = new List<long>();
    var ysellOrderIds = new List<long>();

    using (var parser = new TextFieldParser(csvPath))
    {
        parser.TextFieldType = FieldType.Delimited;
        parser.SetDelimiters(",");
        parser.HasFieldsEnclosedInQuotes = true;

        string[]? headers = parser.ReadFields();
        if (headers == null)
        {
            Console.WriteLine("CSV is empty.");
            server.Disconnect();
            return;
        }

        int orderIdx = Array.FindIndex(headers, h => h.Equals("Order", StringComparison.OrdinalIgnoreCase));
        int platformOrderIdIdx = Array.FindIndex(headers, h => h.Equals("Platform Order ID", StringComparison.OrdinalIgnoreCase));
        int amountIdx = Array.FindIndex(headers, h => h.Equals("Amount", StringComparison.OrdinalIgnoreCase));

        decimal csvAmount = 0m;
        while (!parser.EndOfData)
        {
            string[]? fields = parser.ReadFields();
            if (fields == null) continue;

            if (orderIdx >= 0 && orderIdx < fields.Length)
            {
                var orderNum = fields[orderIdx].Trim();
                if (orderNum.Length > 0)
                {
                    orderNums.Add(orderNum);
                    var tail = orderNum.Split('-').LastOrDefault();
                    if (long.TryParse(tail, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ysellId))
                        ysellOrderIds.Add(ysellId);
                }
            }

            if (platformOrderIdIdx >= 0 && platformOrderIdIdx < fields.Length &&
                long.TryParse(fields[platformOrderIdIdx].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var platformOrderId))
            {
                platformOrderIds.Add(platformOrderId);
            }

            if (amountIdx >= 0 && amountIdx < fields.Length &&
                decimal.TryParse(fields[amountIdx].Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
            {
                csvAmount += amount;
            }
        }

        Console.WriteLine($"CSV rows: {orderNums.Count}");
        Console.WriteLine($"CSV amount: {csvAmount.ToString(CultureInfo.InvariantCulture)}");
    }

    var orderNumSet = "{ " + string.Join(", ", orderNums.Distinct().Select(DaxString)) + " }";
    var platformIdSet = "{ " + string.Join(", ", platformOrderIds.Distinct()) + " }";
    var ysellIdSet = "{ " + string.Join(", ", ysellOrderIds.Distinct()) + " }";

    using var conn = new AdomdConnection($"Data Source=localhost:{port}");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText =
        "EVALUATE\n" +
        "VAR CsvOrderNums = " + orderNumSet + "\n" +
        "VAR CsvPlatformIds = " + platformIdSet + "\n" +
        "VAR CsvYsellIds = " + ysellIdSet + "\n" +
        "RETURN\n" +
        "ROW(\n" +
        "    \"matched_order_num\", CALCULATE(COUNTROWS('bh orders'), TREATAS(CsvOrderNums, 'bh orders'[order_num])),\n" +
        "    \"matched_platform_order_id\", CALCULATE(COUNTROWS('bh orders'), TREATAS(CsvPlatformIds, 'bh orders'[platform_order_id])),\n" +
        "    \"matched_raw_id\", CALCULATE(COUNTROWS('bh orders'), TREATAS(CsvYsellIds, 'bh orders'[id])),\n" +
        "    \"total_bh_orders\", COUNTROWS('bh orders'),\n" +
        "    \"matched_amount_by_order_num\", CALCULATE(SUM('bh orders'[amount_total]), TREATAS(CsvOrderNums, 'bh orders'[order_num])),\n" +
        "    \"matched_p_1731_212_orders\", CALCULATE(DISTINCTCOUNT('bh orders_items'[Order_num]), TREATAS(CsvOrderNums, 'bh orders_items'[Order_num]), 'bh orders_items'[product_id] = \"p-1731-212-CM\"),\n" +
        "    \"matched_p_1731_212_qty\", CALCULATE(SUM('bh orders_items'[qty]), TREATAS(CsvOrderNums, 'bh orders_items'[Order_num]), 'bh orders_items'[product_id] = \"p-1731-212-CM\")\n" +
        ")";

    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
        for (int i = 0; i < reader.FieldCount; i++)
            Console.WriteLine($"{reader.GetName(i)}: {reader.GetValue(i)}");
    }
}
else if (mode == "dimcheck")
{
    PrintDaxResult(port, "Partner product values",
        "EVALUATE " +
        "SUMMARIZECOLUMNS(" +
        "  'bh product_manufacturer'[Партнёрский продукт], " +
        "  \"manufacturer_count\", COUNTROWS('bh product_manufacturer')" +
        ") " +
        "ORDER BY 'bh product_manufacturer'[Партнёрский продукт]");

    PrintDaxResult(port, "Chef/Mix manufacturer rows",
        "EVALUATE " +
        "VAR T = SELECTCOLUMNS(" +
        "  'bh product_manufacturer', " +
        "  \"id\", 'bh product_manufacturer'[id], " +
        "  \"name\", 'bh product_manufacturer'[name], " +
        "  \"partner\", 'bh product_manufacturer'[Партнёрский продукт]" +
        ") " +
        "RETURN FILTER(T, " +
        "  CONTAINSSTRING(LOWER([name] & \"\"), \"chef\") || " +
        "  CONTAINSSTRING(LOWER([partner] & \"\"), \"chef\") || " +
        "  CONTAINSSTRING(LOWER([name] & \"\"), \"mix\") || " +
        "  CONTAINSSTRING(LOWER([partner] & \"\"), \"mix\")" +
        ") " +
        "ORDER BY [id]");

    PrintDaxResult(port, "Company values",
        "EVALUATE 'Справочник компаний' ORDER BY 'Справочник компаний'[ИД Компании]");

    PrintDaxResult(port, "Relevant order statuses",
        "EVALUATE " +
        "FILTER(" +
        "  SELECTCOLUMNS(" +
        "    'bh order_status', " +
        "    \"id\", 'bh order_status'[id], " +
        "    \"status_name\", 'bh order_status'[status_name], " +
        "    \"status_description\", 'bh order_status'[status_description], " +
        "    \"short_description\", 'bh order_status'[short_description]" +
        "  ), " +
        "  [id] IN { 8, 9, 13, 29, 31 }" +
        ") " +
        "ORDER BY [id]");
}
else if (mode == "validatechef")
{
    PrintDaxResult(port, "Chef-Mix via manufacturer slicer",
        "EVALUATE " +
        "FILTER(" +
        "  SUMMARIZECOLUMNS(" +
        "    'bh product_manufacturer'[Партнёрский продукт], " +
        "    \"item_rows\", COUNTROWS('bh orders_items'), " +
        "    \"orders_with_items\", DISTINCTCOUNT('bh orders_items'[Order_num]), " +
        "    \"qty\", SUM('bh orders_items'[qty]), " +
        "    \"revenue\", [Выручка], " +
        "    \"cost\", [Себестоиомсть], " +
        "    \"profit\", [Прибыль]" +
        "  ), " +
        "  'bh product_manufacturer'[Партнёрский продукт] = \"Chef-Mix\"" +
        ")");

    PrintDaxResult(port, "Chef-Mix via company slicer",
        "EVALUATE " +
        "FILTER(" +
        "  SUMMARIZECOLUMNS(" +
        "    'Справочник компаний'[Наименование компании], " +
        "    \"orders\", COUNTROWS('bh orders'), " +
        "    \"amount_total\", SUM('bh orders'[amount_total])" +
        "  ), " +
        "  'Справочник компаний'[Наименование компании] = \"Chef-Mix\"" +
        ")");

    PrintDaxResult(port, "Chef-Mix products",
        "EVALUATE " +
        "ROW(" +
        "  \"products\", CALCULATE(COUNTROWS('bh products'), CONTAINSSTRING('bh products'[ext_id], \"-CM\")), " +
        "  \"products_with_supplier\", CALCULATE(COUNTROWS('bh product_supplier'), CONTAINSSTRING('bh product_supplier'[sku], \"-CM\")), " +
        "  \"product_items\", CALCULATE(COUNTROWS('bh products_items'), CONTAINSSTRING('bh products_items'[sku], \"-CM\"))" +
        ")");

    PrintDaxResult(port, "CSV p-1731-212-CM check",
        "EVALUATE " +
        "FILTER(" +
        "  SUMMARIZECOLUMNS(" +
        "    'bh products'[ext_id], " +
        "    \"orders\", DISTINCTCOUNT('bh orders_items'[Order_num]), " +
        "    \"qty\", SUM('bh orders_items'[qty]), " +
        "    \"revenue\", [Выручка]" +
        "  ), " +
        "  'bh products'[ext_id] = \"p-1731-212-CM\"" +
        ")");
}
else if (mode == "checkorderspage")
{
    PrintDaxResult(port, "Order analysis main matrix sample",
        "EVALUATE " +
        "TOPN(50, " +
        "  SUMMARIZECOLUMNS(" +
        "    'bh orders_items'[Order_num], " +
        "    'bh products'[ext_id], " +
        "    FILTER(VALUES('bh orders_items'[item_type]), 'bh orders_items'[item_type] <> \"from_set\"), " +
        "    FILTER(VALUES('bh order_status'[status_description]), 'bh order_status'[status_description] <> \"status 8\"), " +
        "    \"min_item_type\", MIN('bh orders_items'[item_type]), " +
        "    \"qty\", [Кол-во], " +
        "    \"revenue\", [Выручка], " +
        "    \"shipping\", [Shipping cost], " +
        "    \"cost_sum\", SUM('bh orders_items'[Итоговая себстоимость]), " +
        "    \"refund_qty\", SUM('bh orders_refunds'[qty]), " +
        "    \"refund_pct\", [% возвратов], " +
        "    \"refund_amount\", [Возвраты], " +
        "    \"return_shipping\", [Доставка возврата], " +
        "    \"carton\", [Затраты на картон], " +
        "    \"delivery\", [Доставка], " +
        "    \"vat\", [НДС_], " +
        "    \"profit\", [Прибыль], " +
        "    \"margin\", [Марженальность], " +
        "    \"processing_fee\", [Комиссия за оформление], " +
        "    \"prep_qty_fee\", SUM('bh orders_items'[prep_qty_fee]), " +
        "    \"return_processing_fee\", [Комиссия за возврат], " +
        "    \"return_prep_qty_fee\", SUM('bh orders_refunds'[return_prep_qty_fee])" +
        "  ), " +
        "  [revenue], DESC" +
        ")");

    PrintDaxResult(port, "Order analysis slicer values",
        "EVALUATE " +
        "ROW(" +
        "  \"companies\", COUNTROWS('Справочник компаний'), " +
        "  \"partner_values\", COUNTROWS(VALUES('bh product_manufacturer'[Партнёрский продукт])), " +
        "  \"product_ids\", COUNTROWS(VALUES('bh products'[ext_id])), " +
        "  \"order_nums\", COUNTROWS(VALUES('bh orders_items'[Order_num]))" +
        ")");
}
else if (mode == "checkorderspagefact")
{
    PrintDaxResult(port, "Order analysis main matrix sample with fact product_id",
        "EVALUATE " +
        "TOPN(50, " +
        "  SUMMARIZECOLUMNS(" +
        "    'bh orders_items'[Order_num], " +
        "    'bh orders_items'[product_id], " +
        "    FILTER(VALUES('bh orders_items'[item_type]), 'bh orders_items'[item_type] <> \"from_set\"), " +
        "    FILTER(VALUES('bh order_status'[status_description]), 'bh order_status'[status_description] <> \"status 8\"), " +
        "    \"min_item_type\", MIN('bh orders_items'[item_type]), " +
        "    \"qty\", [РљРѕР»-РІРѕ], " +
        "    \"revenue\", [Р’С‹СЂСѓС‡РєР°], " +
        "    \"shipping\", [Shipping cost]" +
        "  ), " +
        "  [revenue], DESC" +
        ")");
}
else if (mode == "daxfile")
{
    string daxPath = args.Length > 2 ? args[2] : "";
    if (string.IsNullOrWhiteSpace(daxPath) || !File.Exists(daxPath))
    {
        Console.WriteLine($"DAX file not found: {daxPath}");
    }
    else
    {
        int maxRows = args.Length > 3 && int.TryParse(args[3], out var parsedMaxRows) ? parsedMaxRows : 100;
        PrintDaxResult(port, daxPath, File.ReadAllText(daxPath), maxRows);
    }
}
else if (mode == "measures")
{
    string filter = args.Length > 2 ? args[2] : "";
    foreach (Table table in model.Tables)
    {
        foreach (var measure in table.Measures)
        {
            if (!string.IsNullOrWhiteSpace(filter) &&
                !measure.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !table.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var expr = measure.Expression ?? "";
            Console.WriteLine($"=== {table.Name}[{measure.Name}] ===");
            Console.WriteLine(expr.Length > 1200 ? expr[..1200] + "\n...[truncated]" : expr);
            Console.WriteLine();
        }
    }
}
else if (mode == "clearcache")
{
    var databaseId = db.ID ?? db.Name;
    var xmla =
        "<ClearCache xmlns=\"http://schemas.microsoft.com/analysisservices/2003/engine\">" +
        "<Object>" +
        $"<DatabaseID>{System.Security.SecurityElement.Escape(databaseId)}</DatabaseID>" +
        "</Object>" +
        "</ClearCache>";
    server.Execute(xmla);
    Console.WriteLine($"Cleared cache for database: {databaseId}");
}
else if (mode == "orderspagecardinality")
{
    PrintDaxResult(port, "Order analysis cardinality",
        "EVALUATE " +
        "ROW(" +
        "  \"orders\", COUNTROWS(VALUES('bh orders_items'[Order_num])), " +
        "  \"products\", COUNTROWS(VALUES('bh products'[ext_id])), " +
        "  \"order_product_rows\", COUNTROWS(SUMMARIZECOLUMNS('bh orders_items'[Order_num], 'bh products'[ext_id])), " +
        "  \"nonblank_revenue_rows\", COUNTROWS(FILTER(SUMMARIZECOLUMNS('bh orders_items'[Order_num], 'bh products'[ext_id], \"revenue\", [Выручка]), NOT ISBLANK([revenue])))" +
        ")");

    PrintDaxResult(port, "May 2026 cardinality",
        "EVALUATE " +
        "CALCULATETABLE(" +
        "  ROW(" +
        "    \"orders\", COUNTROWS(VALUES('bh orders_items'[Order_num])), " +
        "    \"products\", COUNTROWS(VALUES('bh products'[ext_id])), " +
        "    \"order_product_rows\", COUNTROWS(SUMMARIZECOLUMNS('bh orders_items'[Order_num], 'bh products'[ext_id])), " +
        "    \"nonblank_revenue_rows\", COUNTROWS(FILTER(SUMMARIZECOLUMNS('bh orders_items'[Order_num], 'bh products'[ext_id], \"revenue\", [Выручка]), NOT ISBLANK([revenue])))" +
        "  ), " +
        "  'Календарь'[Год] = 2026, " +
        "  'Календарь'[Месяц/Год] = \"Май 2026\"" +
        ")");
}
else if (mode == "partitionexprs")
{
    var filters = args.Skip(2).ToArray();
    foreach (Table table in model.Tables)
    {
        if (filters.Length > 0 && !filters.Any(f => table.Name.Contains(f, StringComparison.OrdinalIgnoreCase)))
            continue;

        Console.WriteLine($"=== TABLE: {table.Name} ===");
        foreach (Partition p in table.Partitions)
        {
            Console.WriteLine($"--- PARTITION: {p.Name} ({p.Source?.GetType().Name}) ---");
            if (p.Source is MPartitionSource ms)
            {
                Console.WriteLine(ms.Expression ?? "");
            }
            else
            {
                Console.WriteLine("(not an M partition)");
            }
        }
    }
}
else if (mode == "periodcheck")
{
    PrintDaxResult(port, "Rows before 2024",
        "EVALUATE " +
        "ROW(" +
        "  \"bh_orders_total\", COUNTROWS('bh orders'), " +
        "  \"bh_orders_before_2024\", COUNTROWS(FILTER('bh orders', 'bh orders'[payment_date] < DATE(2024, 1, 1))), " +
        "  \"bh_orders_min\", MIN('bh orders'[payment_date]), " +
        "  \"bh_orders_max\", MAX('bh orders'[payment_date]), " +
        "  \"bh_items_total\", COUNTROWS('bh orders_items'), " +
        "  \"bh_items_before_2024\", COUNTROWS(FILTER('bh orders_items', RELATED('bh orders'[payment_date]) < DATE(2024, 1, 1))), " +
        "  \"bh_refunds_total\", COUNTROWS('bh orders_refunds'), " +
        "  \"bh_refunds_before_2024\", COUNTROWS(FILTER('bh orders_refunds', 'bh orders_refunds'[refund_date] < DATE(2024, 1, 1))), " +
        "  \"services_de_before_2024\", COUNTROWS(FILTER('orders_services DE', 'orders_services DE'[activity_date] < DATE(2024, 1, 1))), " +
        "  \"services_pl_before_2024\", COUNTROWS(FILTER('orders_services PL', 'orders_services PL'[activity_date] < DATE(2024, 1, 1))), " +
        "  \"services_lahnstein_before_2024\", COUNTROWS(FILTER('orders_services DE Lahnstein', 'orders_services DE Lahnstein'[activity_date] < DATE(2024, 1, 1))), " +
        "  \"services_kodersdorf_before_2024\", COUNTROWS(FILTER('kodersdorf prep_orders_services', 'kodersdorf prep_orders_services'[activity_date] < DATE(2024, 1, 1))), " +
        "  \"returned_de_before_2024\", COUNTROWS(FILTER('orders_items_returned DE', 'orders_items_returned DE'[created_at] < 1704067200)), " +
        "  \"returned_pl_before_2024\", COUNTROWS(FILTER('orders_items_returned PL', 'orders_items_returned PL'[created_at] < 1704067200)), " +
        "  \"returned_lahnstein_before_2024\", COUNTROWS(FILTER('orders_items_returned DE Lahnstein', 'orders_items_returned DE Lahnstein'[created_at] < 1704067200)), " +
        "  \"returned_kodersdorf_before_2024\", COUNTROWS(FILTER('orders_items_returned DE Kodersdorf', 'orders_items_returned DE Kodersdorf'[created_at] < 1704067200))" +
        ")");
}
else if (mode == "applydatefilter2024")
{
    bool refresh = args.Skip(2).Any(a => a.Equals("refresh", StringComparison.OrdinalIgnoreCase));
    bool refreshServices = args.Skip(2).Any(a => a.Equals("refreshservices", StringComparison.OrdinalIgnoreCase));
    bool refreshProducts = args.Skip(2).Any(a => a.Equals("refreshproducts", StringComparison.OrdinalIgnoreCase));
    var changedTables = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
    int changedPartitions = 0;

    foreach (Table table in model.Tables)
    {
        foreach (Partition p in table.Partitions)
        {
            if (p.Source is not MPartitionSource ms || string.IsNullOrEmpty(ms.Expression))
                continue;

            string expr = ms.Expression;
            if (!ApplyDateFilter2024ToExpression(table.Name, p.Name, ref expr))
                continue;

            ms.Expression = expr;
            changedPartitions++;
            changedTables.Add(table.Name);
            Console.WriteLine($"Updated M: {table.Name} / {p.Name}");
        }
    }

    Console.WriteLine($"Changed partitions: {changedPartitions}");
    model.SaveChanges();
    Console.WriteLine("Saved M expression changes.");

    if (refresh || refreshServices || refreshProducts)
    {
        var refreshTables = refreshServices
            ? new SortedSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "orders_services DE",
                "orders_services PL",
                "orders_services DE Lahnstein",
                "kodersdorf prep_orders_services"
            }
            : refreshProducts
            ? new SortedSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "bh products",
                "bh products_items"
            }
            : new SortedSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "bh orders",
                "bh orders_items",
                "bh orders_refunds",
                "orders DE",
                "orders_services DE",
                "orders PL",
                "orders_services PL",
                "orders DE Lahnstein",
                "orders_services DE Lahnstein",
                "kodersdorf orders",
                "kodersdorf prep_orders_services",
                "orders_items_returned DE",
                "orders_items_returned PL",
                "orders_items_returned DE Lahnstein",
                "orders_items_returned DE Kodersdorf"
            };

        if (!refreshServices && !refreshProducts)
        {
            foreach (Table table in model.Tables)
            {
                if (table.Name.StartsWith("Orders_logs ", StringComparison.Ordinal))
                    refreshTables.Add(table.Name);
            }
        }

        foreach (var tableName in refreshTables)
        {
            var table = model.Tables.Find(tableName);
            if (table == null)
                continue;

            table.RequestRefresh(RefreshType.Full);
            Console.WriteLine($"Requested refresh: {table.Name}");
        }

        model.SaveChanges();
        Console.WriteLine("Refresh completed.");
    }
}
else if (mode == "addysellshop")
{
    var changedTables = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
    int changedPartitions = 0;

    foreach (Table table in model.Tables)
    {
        foreach (Partition p in table.Partitions)
        {
            if (p.Source is not MPartitionSource ms || string.IsNullOrEmpty(ms.Expression))
                continue;

            string expr = ms.Expression;
            if (!AddYsellShopToExpression(table.Name, p.Name, ref expr))
                continue;

            ms.Expression = expr;
            changedPartitions++;
            changedTables.Add(table.Name);
            Console.WriteLine($"Updated M: {table.Name} / {p.Name}");
        }
    }

    if (changedPartitions > 0)
    {
        model.SaveChanges();
        Console.WriteLine($"Saved M expression changes: {changedPartitions} partitions in {string.Join(", ", changedTables)}.");
    }
    else
    {
        Console.WriteLine("M expressions already contain the Ysell site filter.");
    }

    string[] refreshTables =
    {
        "bh orders",
        "bh orders_items",
        "bh orders_refunds",
        "bh products",
        "bh products_items",
        "Customers",
        "Invoice_refund shop"
    };
    foreach (var tableName in refreshTables)
    {
        var table = model.Tables.Find(tableName);
        if (table == null)
            continue;
        table.RequestRefresh(RefreshType.Full);
        Console.WriteLine($"Requested refresh: {table.Name}");
    }
    model.SaveChanges();
    Console.WriteLine("Refresh completed.");
}
else if (mode == "factfieldcardinality")
{
    PrintDaxResult(port, "Order analysis fact-field alternative",
        "EVALUATE " +
        "ROW(" +
        "  \"order_product_rows\", COUNTROWS(SUMMARIZE('bh orders_items', 'bh orders_items'[Order_num], 'bh orders_items'[product_id]))" +
        ")");
}
else if (mode == "productcardinality")
{
    PrintDaxResult(port, "Product cardinality",
        "EVALUATE " +
        "ROW(" +
        "  \"products_dim\", COUNTROWS(VALUES('bh products'[ext_id])), " +
        "  \"products_fact_product_id\", COUNTROWS(VALUES('bh orders_items'[product_id])), " +
        "  \"products_fact_p_id\", COUNTROWS(VALUES('bh orders_items'[p_id])), " +
        "  \"products_fact_check_prod_id\", COUNTROWS(VALUES('bh orders_items'[Check_prod_id]))" +
        ")");
}
else if (mode == "productrelationboth" || mode == "productrelationsingle")
{
    var target = model.Relationships
        .OfType<SingleColumnRelationship>()
        .FirstOrDefault(r =>
            r.FromTable?.Name == "bh orders_items" &&
            r.FromColumn?.Name == "p_id" &&
            r.ToTable?.Name == "bh products" &&
            r.ToColumn?.Name == "id");

    if (target == null)
    {
        Console.WriteLine("Relationship not found: bh orders_items[p_id] -> bh products[id]");
    }
    else
    {
        target.CrossFilteringBehavior = mode == "productrelationboth"
            ? CrossFilteringBehavior.BothDirections
            : CrossFilteringBehavior.OneDirection;
        model.SaveChanges();
        Console.WriteLine($"Set relationship bh orders_items[p_id] -> bh products[id] to {target.CrossFilteringBehavior}");
    }
}
else if (mode == "refundrelationsingle" || mode == "refundrelationboth")
{
    var target = model.Relationships
        .OfType<SingleColumnRelationship>()
        .FirstOrDefault(r =>
            r.FromTable?.Name == "bh orders_refunds" &&
            r.FromColumn?.Name == "order_id" &&
            r.ToTable?.Name == "bh orders_items" &&
            r.ToColumn?.Name == "order_id");

    if (target == null)
    {
        Console.WriteLine("Relationship not found: bh orders_refunds[order_id] -> bh orders_items[order_id]");
    }
    else
    {
        target.CrossFilteringBehavior = mode == "refundrelationboth"
            ? CrossFilteringBehavior.BothDirections
            : CrossFilteringBehavior.OneDirection;
        model.SaveChanges();
        Console.WriteLine($"Set relationship bh orders_refunds[order_id] -> bh orders_items[order_id] to {target.CrossFilteringBehavior}");
    }
}
else if (mode == "optimizerefundmeasures")
{
    var measuresTable = model.Tables.Find("Меры");
    if (measuresTable == null)
    {
        Console.WriteLine("TABLE NOT FOUND: Меры");
    }
    else
    {
        void SetMeasure(string name, string expression)
        {
            var measure = measuresTable.Measures.Find(name);
            if (measure == null)
            {
                measuresTable.Measures.Add(new Microsoft.AnalysisServices.Tabular.Measure
                {
                    Name = name,
                    Expression = expression
                });
                Console.WriteLine($"Added measure: {name}");
                return;
            }

            measure.Expression = expression;
            Console.WriteLine($"Updated measure: {name}");
        }

        SetMeasure(
            "Возвраты",
            "CALCULATE(\n" +
            "    SUM('bh orders_items'[Возвраты сумма]),\n" +
            "    KEEPFILTERS('bh orders_items'[item_type] <> \"from_set\")\n" +
            ")");

        SetMeasure(
            "Возвраты кол-во по одерам в периоде",
            "SUM('bh orders_refunds'[qty])");

        SetMeasure(
            "Кол-во возвратов",
            "CALCULATE(\n" +
            "    SUM('bh orders_items'[Кол-во возвратов Все]),\n" +
            "    KEEPFILTERS('bh orders_items'[item_type] <> \"from_set\")\n" +
            ")");

        SetMeasure(
            "Доставка возврата",
            "SUM('bh orders_items'[Доставка возврата сумма])");

        model.SaveChanges();
        Console.WriteLine("Saved optimized refund measures.");
    }
}
else if (mode == "restorerefundmeasures")
{
    var measuresTable = model.Tables.Find("Меры");
    if (measuresTable == null)
    {
        Console.WriteLine("TABLE NOT FOUND: Меры");
    }
    else
    {
        void SetMeasure(string name, string expression)
        {
            var measure = measuresTable.Measures.Find(name);
            if (measure == null)
            {
                measuresTable.Measures.Add(new Microsoft.AnalysisServices.Tabular.Measure
                {
                    Name = name,
                    Expression = expression
                });
                Console.WriteLine($"Added measure: {name}");
                return;
            }

            measure.Expression = expression;
            Console.WriteLine($"Updated measure: {name}");
        }

        SetMeasure(
            "Возвраты",
            "// Считаем возвраты кроме from_set\n\n" +
            "SUMX(\n" +
            "    FILTER(\n" +
            "        'bh orders_refunds',\n" +
            "        'bh orders_refunds'[Item_type] <> \"from_set\"\n" +
            "    ),\n" +
            "    'bh orders_refunds'[refund_sum]\n" +
            ") * -1");

        SetMeasure(
            "Доставка возврата",
            "SUMX(\n" +
            "    'bh orders_refunds',\n" +
            "    'bh orders_refunds'[Доставка за ворзврат]\n" +
            ")");

        SetMeasure(
            "Возвраты кол-во по одерам в периоде",
            "SUMX(\n" +
            "    'bh orders_refunds',\n" +
            "    'bh orders_refunds'[qty]\n" +
            ")");

        SetMeasure(
            "Возвраты (быстро)",
            "CALCULATE(\n" +
            "    SUM('bh orders_items'[Возвраты сумма]),\n" +
            "    KEEPFILTERS('bh orders_items'[item_type] <> \"from_set\")\n" +
            ")");

        SetMeasure(
            "Доставка возврата (быстро)",
            "SUM('bh orders_items'[Доставка возврата сумма])");

        SetMeasure(
            "Кол-во возвратов (быстро)",
            "CALCULATE(\n" +
            "    SUM('bh orders_items'[Кол-во возвратов Все]),\n" +
            "    KEEPFILTERS('bh orders_items'[item_type] <> \"from_set\")\n" +
            ")");

        model.SaveChanges();
        Console.WriteLine("Restored reference refund measures and saved fast alternatives.");
    }
}
else if (mode == "additemreturnshipping")
{
    var itemsTable = model.Tables.Find("bh orders_items");
    if (itemsTable == null)
    {
        Console.WriteLine("TABLE NOT FOUND: bh orders_items");
    }
    else
    {
        const string columnName = "Доставка возврата сумма";
        var expression =
            "VAR CurrentOrder = 'bh orders_items'[Order_num]\n" +
            "VAR CurrentProduct = 'bh orders_items'[product_id]\n" +
            "RETURN\n" +
            "CALCULATE(\n" +
            "    SUM('bh orders_refunds'[Доставка за ворзврат]),\n" +
            "    FILTER(\n" +
            "        'bh orders_refunds',\n" +
            "        'bh orders_refunds'[bh.orders.order_num] = CurrentOrder\n" +
            "            && 'bh orders_refunds'[product_ext_id] = CurrentProduct\n" +
            "    )\n" +
            ")";

        var existing = itemsTable.Columns.Find(columnName) as CalculatedColumn;
        if (existing == null)
        {
            itemsTable.Columns.Add(new CalculatedColumn
            {
                Name = columnName,
                Expression = expression,
                DataType = DataType.Double,
                FormatString = "0.00"
            });
            Console.WriteLine($"Added calculated column: bh orders_items[{columnName}]");
        }
        else
        {
            existing.Expression = expression;
            existing.DataType = DataType.Double;
            existing.FormatString = "0.00";
            Console.WriteLine($"Updated calculated column: bh orders_items[{columnName}]");
        }

        var measuresTable = model.Tables.Find("Меры");
        var measure = measuresTable?.Measures.Find("Доставка возврата");
        if (measure == null)
        {
            Console.WriteLine("Measure not found: Меры[Доставка возврата]");
        }
        else
        {
            measure.Expression = "SUM('bh orders_items'[Доставка возврата сумма])";
            Console.WriteLine("Updated measure: Доставка возврата");
        }

        model.RequestRefresh(RefreshType.Calculate);
        model.SaveChanges();
        Console.WriteLine("Saved model changes and requested calculation refresh.");
    }
}
else if (mode == "addusedcondition")
{
    var productsTable = model.Tables.Find("bh products");
    if (productsTable == null)
    {
        Console.WriteLine("TABLE NOT FOUND: bh products");
    }
    else if (productsTable.Columns.Find("condition") == null)
    {
        Console.WriteLine("COLUMN NOT FOUND: bh products[condition]");
    }
    else
    {
        const string columnName = "Состояние товара (по Condition)";
        const string expression =
            "VAR ProductCondition = TRIM(COALESCE('bh products'[condition], \"\"))\n" +
            "RETURN\n" +
            "IF(LOWER(ProductCondition) = \"usedlikenew\", \"Б/у\", \"Новый / не указан\")";

        var conditionColumn = productsTable.Columns.Find(columnName) as CalculatedColumn;
        if (conditionColumn == null)
        {
            productsTable.Columns.Add(new CalculatedColumn
            {
                Name = columnName,
                Expression = expression,
                DataType = DataType.String
            });
            Console.WriteLine($"Added calculated column: bh products[{columnName}]");
        }
        else
        {
            conditionColumn.Expression = expression;
            conditionColumn.DataType = DataType.String;
            Console.WriteLine($"Updated calculated column: bh products[{columnName}]");
        }

        model.RequestRefresh(RefreshType.Calculate);
        model.SaveChanges();
        Console.WriteLine("Saved product condition classification and requested calculation refresh.");
    }
}
else if (mode == "addprepfmeasures")
{
    var itemsTable = model.Tables.Find("bh orders_items");
    var measuresTable = model.Tables.Find("Меры");
    if (itemsTable == null)
    {
        Console.WriteLine("TABLE NOT FOUND: bh orders_items");
    }
    else if (measuresTable == null)
    {
        Console.WriteLine("TABLE NOT FOUND: Меры");
    }
    else
    {
        const string returnPrepColumnName = "Преп сервис возврата единицы сумма";
        var returnPrepExpression =
            "VAR CurrentOrder = 'bh orders_items'[Order_num]\n" +
            "VAR CurrentProduct = 'bh orders_items'[product_id]\n" +
            "RETURN\n" +
            "CALCULATE(\n" +
            "    SUM('bh orders_refunds'[return_prep_qty_fee]),\n" +
            "    FILTER(\n" +
            "        'bh orders_refunds',\n" +
            "        'bh orders_refunds'[bh.orders.order_num] = CurrentOrder\n" +
            "            && 'bh orders_refunds'[product_ext_id] = CurrentProduct\n" +
            "    )\n" +
            ")";

        var returnPrepColumn = itemsTable.Columns.Find(returnPrepColumnName) as CalculatedColumn;
        if (returnPrepColumn == null)
        {
            itemsTable.Columns.Add(new CalculatedColumn
            {
                Name = returnPrepColumnName,
                Expression = returnPrepExpression,
                DataType = DataType.Double,
                FormatString = "0.00"
            });
            Console.WriteLine($"Added calculated column: bh orders_items[{returnPrepColumnName}]");
        }
        else
        {
            returnPrepColumn.Expression = returnPrepExpression;
            returnPrepColumn.DataType = DataType.Double;
            returnPrepColumn.FormatString = "0.00";
            Console.WriteLine($"Updated calculated column: bh orders_items[{returnPrepColumnName}]");
        }

        void SetMeasure(string name, string expression)
        {
            var measure = measuresTable.Measures.Find(name);
            if (measure == null)
            {
                measuresTable.Measures.Add(new Microsoft.AnalysisServices.Tabular.Measure
                {
                    Name = name,
                    Expression = expression
                });
                Console.WriteLine($"Added measure: {name}");
                return;
            }

            measure.Expression = expression;
            Console.WriteLine($"Updated measure: {name}");
        }

        SetMeasure(
            "Преп сервис за единицу товара",
            "SUM('bh orders_items'[prep_qty_fee])");

        SetMeasure(
            "Преп сервис за возврат единицы товара",
            "SUM('bh orders_items'[Преп сервис возврата единицы сумма])");

        model.RequestRefresh(RefreshType.Calculate);
        model.SaveChanges();
        Console.WriteLine("Saved prep service measures and requested calculation refresh.");
    }
}
else if (mode == "addprepmeasuresfast")
{
    var measuresTable = model.Tables.Find("Меры");
    if (measuresTable == null)
    {
        Console.WriteLine("TABLE NOT FOUND: Меры");
    }
    else
    {
        void SetMeasure(string name, string expression)
        {
            var measure = measuresTable.Measures.Find(name);
            if (measure == null)
            {
                measuresTable.Measures.Add(new Microsoft.AnalysisServices.Tabular.Measure
                {
                    Name = name,
                    Expression = expression
                });
                Console.WriteLine($"Added measure: {name}");
                return;
            }

            measure.Expression = expression;
            Console.WriteLine($"Updated measure: {name}");
        }

        SetMeasure(
            "Кол-во возвратов",
            "CALCULATE(\n" +
            "    SUM('bh orders_items'[Кол-во возвратов Все]),\n" +
            "    KEEPFILTERS('bh orders_items'[item_type] <> \"from_set\")\n" +
            ")");

        SetMeasure(
            "Преп сервис за единицу товара",
            "SUM('bh orders_items'[prep_qty_fee])");

        SetMeasure(
            "Преп сервис за возврат единицы товара",
            "CALCULATE(\n" +
            "    SUM('bh orders_items'[Кол-во возвратов Все]),\n" +
            "    KEEPFILTERS('bh orders_items'[item_type] <> \"from_set\"),\n" +
            "    KEEPFILTERS('bh orders_items'[order_status] IN { 29, 31 })\n" +
            ")");

        model.SaveChanges();
        Console.WriteLine("Saved fast prep service measures.");
    }
}
else if (mode == "fixmultisetordercosts")
{
    var itemsTable = model.Tables.Find("bh orders_items");
    var productsTable = model.Tables.Find("bh products");
    var measuresTable = model.Tables.Find("Меры");

    if (itemsTable == null || productsTable == null || measuresTable == null)
    {
        Console.WriteLine("Required table not found: bh orders_items, bh products, or Меры.");
    }
    else
    {
        const string setCostColumnName = "Финальная себестоимость (для сетов)";
        var setCostColumn = itemsTable.Columns.Find(setCostColumnName) as CalculatedColumn;
        if (setCostColumn == null)
            throw new InvalidOperationException($"Calculated column not found: bh orders_items[{setCostColumnName}]");

        setCostColumn.Expression =
            "VAR CurrentOrderId = 'bh orders_items'[order_id]\n" +
            "VAR CurrentSetId = 'bh orders_items'[Check_prod_id]\n" +
            "VAR CurrentSetQty = 'bh orders_items'[qty]\n" +
            "VAR OrderComponents =\n" +
            "    SELECTCOLUMNS(\n" +
            "        SUMMARIZE(\n" +
            "            FILTER(\n" +
            "                ALL('bh orders_items'),\n" +
            "                'bh orders_items'[order_id] = CurrentOrderId\n" +
            "                    && 'bh orders_items'[item_type] = \"from_set\"\n" +
            "            ),\n" +
            "            'bh orders_items'[Check_prod_id]\n" +
            "        ),\n" +
            "        \"ComponentId\", 'bh orders_items'[Check_prod_id]\n" +
            "    )\n" +
            "RETURN\n" +
            "IF(\n" +
            "    'bh orders_items'[item_type] = \"set\",\n" +
            "    SUMX(\n" +
            "        OrderComponents,\n" +
            "        VAR ComponentId = [ComponentId]\n" +
            "        VAR ComponentCostInOrder =\n" +
            "            SUMX(\n" +
            "                FILTER(\n" +
            "                    ALL('bh orders_items'),\n" +
            "                    'bh orders_items'[order_id] = CurrentOrderId\n" +
            "                        && 'bh orders_items'[item_type] = \"from_set\"\n" +
            "                        && 'bh orders_items'[Check_prod_id] = ComponentId\n" +
            "                ),\n" +
            "                'bh orders_items'[Актуальная себестоимость]\n" +
            "            )\n" +
            "        VAR CurrentSetUsesComponent =\n" +
            "            COUNTROWS(\n" +
            "                FILTER(\n" +
            "                    ALL('Сеты'),\n" +
            "                    'Сеты'[set_ext_id] = CurrentSetId\n" +
            "                        && 'Сеты'[product_id] = ComponentId\n" +
            "                )\n" +
            "            ) > 0\n" +
            "        VAR MappedComponentSetDemand =\n" +
            "            SUMX(\n" +
            "                FILTER(\n" +
            "                    ALL('bh orders_items'),\n" +
            "                    'bh orders_items'[order_id] = CurrentOrderId\n" +
            "                        && 'bh orders_items'[item_type] = \"set\"\n" +
            "                ),\n" +
            "                VAR OtherSetId = 'bh orders_items'[Check_prod_id]\n" +
            "                VAR OtherSetQty = 'bh orders_items'[qty]\n" +
            "                VAR UsesComponent =\n" +
            "                    COUNTROWS(\n" +
            "                        FILTER(\n" +
            "                            ALL('Сеты'),\n" +
            "                            'Сеты'[set_ext_id] = OtherSetId\n" +
            "                                && 'Сеты'[product_id] = ComponentId\n" +
            "                        )\n" +
            "                    ) > 0\n" +
            "                RETURN IF(UsesComponent, OtherSetQty, 0)\n" +
            "            )\n" +
            "        VAR AllSetDemand =\n" +
            "            SUMX(\n" +
            "                FILTER(\n" +
            "                    ALL('bh orders_items'),\n" +
            "                    'bh orders_items'[order_id] = CurrentOrderId\n" +
            "                        && 'bh orders_items'[item_type] = \"set\"\n" +
            "                ),\n" +
            "                'bh orders_items'[qty]\n" +
            "            )\n" +
            "        VAR AllocationQty =\n" +
            "            IF(\n" +
            "                MappedComponentSetDemand > 0,\n" +
            "                IF(CurrentSetUsesComponent, CurrentSetQty, 0),\n" +
            "                CurrentSetQty\n" +
            "            )\n" +
            "        VAR AllocationDemand =\n" +
            "            IF(MappedComponentSetDemand > 0, MappedComponentSetDemand, AllSetDemand)\n" +
            "        RETURN\n" +
            "            DIVIDE(ComponentCostInOrder * AllocationQty, AllocationDemand)\n" +
            "    )\n" +
            ")";

        const string eligibilityColumnName = "Aquade service eligible";
        var eligibilityExpression =
            "VAR HasEligibleTag =\n" +
            "    COUNTROWS(\n" +
            "        FILTER(\n" +
            "            RELATEDTABLE('Products_tags'),\n" +
            "            VAR TagName = LOWER(COALESCE('Products_tags'[name], \"\"))\n" +
            "            RETURN\n" +
            "                CONTAINSSTRING(TagName, \"badewanne\")\n" +
            "                    || CONTAINSSTRING(TagName, \"jacuzzi\")\n" +
            "                    || CONTAINSSTRING(TagName, \"outdoor_whirlpool\")\n" +
            "                    || TagName IN { \"ulm\", \"neu_ulm\", \"koblenz\", \"kassel\", \"hamburg\", \"wolfsburg\", \"essen\", \"marburg\" }\n" +
            "        )\n" +
            "    ) > 0\n" +
            "RETURN HasEligibleTag";

        var eligibilityColumn = productsTable.Columns.Find(eligibilityColumnName) as CalculatedColumn;
        if (eligibilityColumn == null)
        {
            eligibilityColumn = new CalculatedColumn
            {
                Name = eligibilityColumnName,
                Expression = eligibilityExpression,
                DataType = DataType.Boolean,
                IsHidden = true
            };
            productsTable.Columns.Add(eligibilityColumn);
        }
        else
        {
            eligibilityColumn.Expression = eligibilityExpression;
            eligibilityColumn.DataType = DataType.Boolean;
            eligibilityColumn.IsHidden = true;
        }

        var serviceMeasure = measuresTable.Measures.Find("Service Aquade");
        if (serviceMeasure == null)
            throw new InvalidOperationException("Measure not found: Меры[Service Aquade]");

        serviceMeasure.Expression =
            "VAR CurrentOrders =\n" +
            "    FILTER(\n" +
            "        VALUES('bh orders_items'[Order_num]),\n" +
            "        NOT ISBLANK('bh orders_items'[Order_num])\n" +
            "    )\n" +
            "RETURN\n" +
            "    SUMX(\n" +
            "        CurrentOrders,\n" +
            "        VAR CurrentOrder = 'bh orders_items'[Order_num]\n" +
            "        VAR OrderServiceCost =\n" +
            "            CALCULATE(\n" +
            "                SUM('orders_services DE'[price]),\n" +
            "                REMOVEFILTERS('bh orders_items'),\n" +
            "                KEEPFILTERS('orders_services DE'[type] = \"service\"),\n" +
            "                KEEPFILTERS('orders_services DE'[service_id] IN { 237, 241, 242 }),\n" +
            "                KEEPFILTERS(ISBLANK('orders_services DE'[deleted_at])),\n" +
            "                TREATAS({ CurrentOrder }, 'orders_services DE'[Order_num])\n" +
            "            )\n" +
            "        VAR VisibleEligibleQty =\n" +
            "            CALCULATE(\n" +
            "                SUM('bh orders_items'[qty]),\n" +
            "                TREATAS({ CurrentOrder }, 'bh orders_items'[Order_num]),\n" +
            "                KEEPFILTERS('bh orders_items'[item_type] <> \"from_set\"),\n" +
            "                KEEPFILTERS('bh products'[Aquade service eligible] = TRUE())\n" +
            "            )\n" +
            "        VAR AllEligibleQtyInOrder =\n" +
            "            CALCULATE(\n" +
            "                SUM('bh orders_items'[qty]),\n" +
            "                REMOVEFILTERS('bh products'),\n" +
            "                REMOVEFILTERS('bh orders_items'[product_id]),\n" +
            "                REMOVEFILTERS('bh orders_items'[p_id]),\n" +
            "                REMOVEFILTERS('bh orders_items'[sku]),\n" +
            "                REMOVEFILTERS('bh orders_items'[item_type]),\n" +
            "                TREATAS({ CurrentOrder }, 'bh orders_items'[Order_num]),\n" +
            "                'bh orders_items'[item_type] <> \"from_set\",\n" +
            "                'bh products'[Aquade service eligible] = TRUE()\n" +
            "            )\n" +
            "        RETURN\n" +
            "            OrderServiceCost * DIVIDE(VisibleEligibleQty, AllEligibleQtyInOrder)\n" +
            "    )";

        model.RequestRefresh(RefreshType.Calculate);
        model.SaveChanges();
        Console.WriteLine("Updated multi-set component cost allocation.");
        Console.WriteLine("Added/updated hidden Aquade service eligibility column.");
        Console.WriteLine("Updated Service Aquade allocation measure.");
    }
}
else if (mode == "fixorderspage")
{
    var measuresTable = model.Tables.Find("Меры");
    if (measuresTable == null)
    {
        Console.WriteLine("TABLE NOT FOUND: Меры");
    }
    else
    {
        var alias = measuresTable.Measures.Find("Марженальность");
        if (alias == null)
        {
            measuresTable.Measures.Add(new Microsoft.AnalysisServices.Tabular.Measure
            {
                Name = "Марженальность",
                Expression = "[Маржинальность]",
                FormatString = "0.00%;-0.00%;0.00%"
            });
            Console.WriteLine("Added measure alias: Меры[Марженальность] = [Маржинальность]");
        }
        else
        {
            alias.Expression = "[Маржинальность]";
            alias.FormatString = "0.00%;-0.00%;0.00%";
            Console.WriteLine("Updated measure alias: Меры[Марженальность] = [Маржинальность]");
        }
        model.SaveChanges();
        Console.WriteLine("Saved model changes.");
    }
}
else if (mode == "columns")
{
    string[] keyTables = args.Length > 2
        ? args.Skip(2).ToArray()
        : new[] { "bh orders_items", "bh orders_refunds", "bh orders", "bh products" };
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
else if (mode == "exprs")
{
    string[] selectedTables = args.Length > 2 ? args.Skip(2).ToArray() : model.Tables.Select(t => t.Name).ToArray();
    foreach (var tname in selectedTables)
    {
        var t = model.Tables.Find(tname);
        if (t == null) { Console.WriteLine($"TABLE NOT FOUND: {tname}"); continue; }
        Console.WriteLine($"=== TABLE: {t.Name} ===");
        foreach (var col in t.Columns.OfType<CalculatedColumn>())
        {
            Console.WriteLine($"--- COLUMN [{col.Name}] ---");
            Console.WriteLine(col.Expression);
        }
        foreach (var measure in t.Measures)
        {
            Console.WriteLine($"--- MEASURE [{measure.Name}] ---");
            Console.WriteLine(measure.Expression);
        }
        Console.WriteLine();
    }
}
else if (mode == "refreshchef")
{
    string[] chefTables =
    {
        "bh products",
        "bh products_items",
        "bh product_supplier",
        "Справочник компаний",
        "bh orders",
        "bh orders_items",
        "bh orders_refunds"
    };

    foreach (var tableName in chefTables)
    {
        var table = model.Tables.Find(tableName);
        if (table == null)
        {
            Console.WriteLine($"TABLE NOT FOUND: {tableName}");
            continue;
        }

        var partition = table.Partitions.Find("Chef-Mix");
        if (partition == null)
        {
            Console.WriteLine($"PARTITION NOT FOUND: {tableName} / Chef-Mix");
            continue;
        }

        partition.RequestRefresh(RefreshType.Full);
        Console.WriteLine($"Requested refresh: {tableName} / Chef-Mix");
    }

    Console.WriteLine("Saving refresh request...");
    model.SaveChanges();
    Console.WriteLine("Refresh request submitted.");
}
else if (mode == "relations")
{
    foreach (var rel in model.Relationships.OfType<SingleColumnRelationship>())
    {
        Console.WriteLine(
            $"{rel.FromTable.Name}[{rel.FromColumn.Name}] -> " +
            $"{rel.ToTable.Name}[{rel.ToColumn.Name}] | " +
            $"{rel.CrossFilteringBehavior} | Active={rel.IsActive}");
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
    const long chefMixCompanyId = 1731L;
    const long chefMixManufacturerId = 1460L;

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
            "  " + chefMixCompanyId + " AS company_platform_id, " +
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
            "  CONCAT(COALESCE(CAST(p.ext_id AS CHAR), CONCAT('p-1731-', p.id)), '-CM') AS product_id, " +
            "  CONCAT(COALESCE(CAST(p.ext_id AS CHAR), CONCAT('p-1731-', p.id)), '-CM') AS sku, " +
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
            "  CAST(r.id AS SIGNED) + " + idOffset + " AS id, " +
            "  r.invoice_number, " +
            "  '' AS refund_ext_id, " +
            "  NULL AS item_id, " +
            "  CAST(r.order_id AS SIGNED) + " + idOffset + " AS order_id, " +
            "  CONCAT(COALESCE(CAST(r.product_ext_id AS CHAR), CONCAT('p-1731-', r.product_id)), '-CM') AS sku, " +
            "  CONCAT(COALESCE(CAST(r.product_ext_id AS CHAR), CONCAT('p-1731-', r.product_id)), '-CM') AS product_ext_id, " +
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
            "  CASE WHEN r.product_id IS NULL THEN NULL ELSE CAST(r.product_id AS SIGNED) + " + idOffset + " END AS product_id, " +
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

    // 4. bh products
    // Adds Chef-Mix products with unique ext_id suffix so existing BH p-1731-* products
    // do not collide on product slicers and ext_id relationships.
    string productsExpr =
        "let\r\n" +
        "    Source = MySQL.Database(\"" + cm + "\", \"" + cmDb + "\", [\r\n" +
        "        Query = \"" +
            "SELECT " +
            "  CAST(p.id AS SIGNED) + " + idOffset + " AS id, " +
            "  CONCAT(COALESCE(CAST(p.ext_id AS CHAR), CONCAT('p-1731-', p.id)), '-CM') AS ext_id, " +
            "  " + chefMixManufacturerId + " AS manufacturer_id, " +
            "  p.weight, " +
            "  p.responsible_user_id, " +
            "  p.product_image, " +
            "  NULL AS `type`, " +
            "  NULL AS owner, " +
            "  NULL AS box_qty, " +
            "  NULL AS handler, " +
            "  NULL AS delivery, " +
            "  NULL AS `condition`, " +
            "  NULL AS DimensionD, " +
            "  NULL AS DimensionH, " +
            "  NULL AS DimensionL, " +
            "  NULL AS DimensionW, " +
            "  NULL AS ebay_status, " +
            "  NULL AS dimensionDiam, " +
            "  NULL AS idialo_status, " +
            "  NULL AS PackageDimensionD, " +
            "  NULL AS PackageDimensionH, " +
            "  NULL AS PackageDimensionW, " +
            "  NULL AS `use`, " +
            "  NULL AS volume, " +
            "  NULL AS idealo_eans, " +
            "  NULL AS idealo_found_by, " +
            "  NULL AS packageWeightUnits, " +
            "  NULL AS packageDimensionUnits, " +
            "  NULL AS ydisk, " +
            "  NULL AS ebayStatus, " +
            "  NULL AS variation_id, " +
            "  NULL AS gdrive, " +
            "  NULL AS productWeight, " +
            "  NULL AS dimensionUnits, " +
            "  NULL AS productWeightUnits, " +
            "  NULL AS SupTopSel, " +
            "  NULL AS weightUnits, " +
            "  NULL AS setQty, " +
            "  NULL AS base_product_id, " +
            "  NULL AS typex, " +
            "  NULL AS set_price, " +
            "  NULL AS set_price_handler, " +
            "  NULL AS MasterboxWeight, " +
            "  NULL AS MasterboxDimensionD, " +
            "  NULL AS MasterboxDimensionH, " +
            "  NULL AS MasterboxDimensionW, " +
            "  NULL AS masterboxWeightUnits, " +
            "  NULL AS masterboxDimensionUnits, " +
            "  NULL AS tariff_codes " +
            "FROM products p " +
            "WHERE p.id IN ( " +
            "  SELECT DISTINCT oi.p_id " +
            "  FROM orders_items oi " +
            "  JOIN orders o ON oi.order_id = o.id " +
            "  WHERE o.order_source = 'shop' " +
            "    AND oi.item_type <> 'from_set'" +
            ")" +
        "\"]),\r\n" +
        "    #\"Typed\" = Table.TransformColumnTypes(Source, {\r\n" +
        "        {\"id\",                  Int64.Type},\r\n" +
        "        {\"ext_id\",              type text},\r\n" +
        "        {\"manufacturer_id\",     Int64.Type},\r\n" +
        "        {\"weight\",              type number},\r\n" +
        "        {\"responsible_user_id\", Int64.Type},\r\n" +
        "        {\"product_image\",       type text}\r\n" +
        "    })\r\n" +
        "in\r\n" +
        "    #\"Typed\"";

    // 5. bh products_items
    string productsItemsExpr =
        "let\r\n" +
        "    Source = MySQL.Database(\"" + cm + "\", \"" + cmDb + "\", [\r\n" +
        "        Query = \"" +
            "SELECT " +
            "  CAST(p.id AS SIGNED) + " + idOffset + " AS id, " +
            "  CAST(p.id AS SIGNED) + " + idOffset + " AS product_id, " +
            "  'woocommerce' AS platform, " +
            "  CONCAT(COALESCE(CAST(p.ext_id AS CHAR), CONCAT('p-1731-', p.id)), '-CM') AS sku, " +
            "  1 AS is_our_product, " +
            "  NULL AS asin " +
            "FROM products p " +
            "WHERE p.id IN ( " +
            "  SELECT DISTINCT oi.p_id " +
            "  FROM orders_items oi " +
            "  JOIN orders o ON oi.order_id = o.id " +
            "  WHERE o.order_source = 'shop' " +
            "    AND oi.item_type <> 'from_set'" +
            ")" +
        "\"]),\r\n" +
        "    #\"Typed\" = Table.TransformColumnTypes(Source, {\r\n" +
        "        {\"id\",             Int64.Type},\r\n" +
        "        {\"product_id\",     Int64.Type},\r\n" +
        "        {\"platform\",       type text},\r\n" +
        "        {\"sku\",            type text},\r\n" +
        "        {\"is_our_product\", Int64.Type},\r\n" +
        "        {\"asin\",           type text}\r\n" +
        "    })\r\n" +
        "in\r\n" +
        "    #\"Typed\"";

    // 6. bh product_supplier
    // One synthetic supplier row per Chef-Mix product makes cost/profit measures use 1731 purchase_price.
    string productSupplierExpr =
        "let\r\n" +
        "    Source = MySQL.Database(\"" + cm + "\", \"" + cmDb + "\", [\r\n" +
        "        Query = \"" +
            "SELECT " +
            "  CAST(p.id AS SIGNED) + " + idOffset + " AS id, " +
            "  CAST(p.id AS SIGNED) + " + idOffset + " AS product_id, " +
            "  NULL AS supplier_id, " +
            "  CONCAT(COALESCE(CAST(p.ext_id AS CHAR), CONCAT('p-1731-', p.id)), '-CM') AS supplier_num, " +
            "  CONCAT(COALESCE(CAST(p.ext_id AS CHAR), CONCAT('p-1731-', p.id)), '-CM') AS sku, " +
            "  NULL AS note, " +
            "  NULL AS url, " +
            "  NULL AS qty, " +
            "  p.purchase_price AS price, " +
            "  NULL AS discount_price, " +
            "  0 AS discount_enabled, " +
            "  NULL AS discount_qty, " +
            "  NULL AS staffel, " +
            "  TRUE AS main, " +
            "  FALSE AS virt_sku, " +
            "  FALSE AS not_available, " +
            "  NULL AS options, " +
            "  NULL AS created_at, " +
            "  NULL AS updated_at, " +
            "  NULL AS created_by_user, " +
            "  NULL AS updated_by_user, " +
            "  'Chef-Mix' AS name, " +
            "  FALSE AS regular, " +
            "  NULL AS regular_interval, " +
            "  NULL AS regular_qty, " +
            "  NULL AS price_tiers, " +
            "  NULL AS units_per_package, " +
            "  FALSE AS ex_main, " +
            "  0 AS api_import, " +
            "  0 AS api_wishlist " +
            "FROM products p " +
            "WHERE p.id IN ( " +
            "  SELECT DISTINCT oi.p_id " +
            "  FROM orders_items oi " +
            "  JOIN orders o ON oi.order_id = o.id " +
            "  WHERE o.order_source = 'shop' " +
            "    AND oi.item_type <> 'from_set'" +
            ")" +
        "\"]),\r\n" +
        "    #\"Typed\" = Table.TransformColumnTypes(Source, {\r\n" +
        "        {\"id\",                 Int64.Type},\r\n" +
        "        {\"product_id\",         Int64.Type},\r\n" +
        "        {\"supplier_id\",        Int64.Type},\r\n" +
        "        {\"supplier_num\",       type text},\r\n" +
        "        {\"sku\",                type text},\r\n" +
        "        {\"qty\",                Int64.Type},\r\n" +
        "        {\"price\",              type number},\r\n" +
        "        {\"discount_price\",     type number},\r\n" +
        "        {\"discount_enabled\",   Int64.Type},\r\n" +
        "        {\"discount_qty\",       Int64.Type},\r\n" +
        "        {\"staffel\",            type number},\r\n" +
        "        {\"main\",               type logical},\r\n" +
        "        {\"virt_sku\",           type logical},\r\n" +
        "        {\"not_available\",      type logical},\r\n" +
        "        {\"created_at\",         type datetime},\r\n" +
        "        {\"updated_at\",         type datetime},\r\n" +
        "        {\"name\",               type text},\r\n" +
        "        {\"regular\",            type logical},\r\n" +
        "        {\"regular_interval\",   Int64.Type},\r\n" +
        "        {\"regular_qty\",        Int64.Type},\r\n" +
        "        {\"units_per_package\",  Int64.Type},\r\n" +
        "        {\"ex_main\",            type logical},\r\n" +
        "        {\"api_import\",         Int64.Type},\r\n" +
        "        {\"api_wishlist\",       Int64.Type}\r\n" +
        "    })\r\n" +
        "in\r\n" +
        "    #\"Typed\"";

    // 7. Справочник компаний
    string companyExpr =
        "let\r\n" +
        "    Source = #table(type table [#\"ИД Компании\" = Int64.Type, #\"Наименование компании\" = text], {{"
            + chefMixCompanyId + ", \"Chef-Mix\"}})\r\n" +
        "in\r\n" +
        "    Source";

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

    void EnsureOrderAnalysisCompatibility()
    {
        var measuresTable = model.Tables.Find("Меры");
        if (measuresTable == null)
        {
            Console.WriteLine("WARNING: table 'Меры' not found — cannot add order-analysis measure alias.");
            return;
        }

        var alias = measuresTable.Measures.Find("Марженальность");
        if (alias == null)
        {
            measuresTable.Measures.Add(new Microsoft.AnalysisServices.Tabular.Measure
            {
                Name = "Марженальность",
                Expression = "[Маржинальность]",
                FormatString = "0.00%;-0.00%;0.00%"
            });
            Console.WriteLine("  Added compatibility measure 'Марженальность'");
        }
        else
        {
            alias.Expression = "[Маржинальность]";
            alias.FormatString = "0.00%;-0.00%;0.00%";
            Console.WriteLine("  Updated compatibility measure 'Марженальность'");
        }
    }

    Console.WriteLine("Applying Chef-Mix partitions...");
    ApplyPartition("bh orders",         "Chef-Mix", ordersExpr);
    ApplyPartition("bh orders_items",   "Chef-Mix", ordersItemsExpr);
    ApplyPartition("bh orders_refunds", "Chef-Mix", refundsExpr);
    ApplyPartition("bh products",       "Chef-Mix", productsExpr);
    ApplyPartition("bh products_items", "Chef-Mix", productsItemsExpr);
    ApplyPartition("bh product_supplier", "Chef-Mix", productSupplierExpr);
    ApplyPartition("Справочник компаний", "Chef-Mix", companyExpr);
    EnsureOrderAnalysisCompatibility();

    Console.WriteLine("Saving changes to model...");
    model.SaveChanges();
    Console.WriteLine("Done.\nNow in Power BI Desktop: Home → Refresh to load Chef-Mix data.");
    Console.WriteLine($"\nExpected: 465 Chef-Mix orders, 968 item rows, 39 products, 5 refunds.");
}
else
{
    Console.WriteLine($"Unknown mode '{mode}'. Use: dotnet run [explore|columns|checkcsv|dimcheck|validatechef|checkorderspage|orderspagecardinality|partitionexprs|periodcheck|productcardinality|applydatefilter2024|fixorderspage|exprs|refreshchef|relations|apply]");
}

server.Disconnect();
