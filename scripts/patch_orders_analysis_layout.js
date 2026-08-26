const fs = require("fs");
const path = require("path");

const layoutPath = process.argv[2] || path.join("pbix_temp", "Report", "Layout");
const targetVisualName = "dad4af049cce85920a77";
const oldQueryRef = "bh products.ext_id";
const newQueryRef = "bh orders_items.product_id";
const productDisplayName = "ИД Продукта/СКУ";

function readLayout(filePath) {
  return JSON.parse(fs.readFileSync(filePath, "utf16le"));
}

function writeLayout(filePath, layout) {
  fs.writeFileSync(filePath, JSON.stringify(layout), "utf16le");
}

function patchColumnBySource(column) {
  if (!column || !column.Expression || !column.Expression.SourceRef) return false;

  const sourceRef = column.Expression.SourceRef;
  if (sourceRef.Source !== "b" || column.Property !== "ext_id") return false;

  delete sourceRef.Entity;
  sourceRef.Source = "b1";
  column.Property = "product_id";
  return true;
}

function patchColumnByEntity(column) {
  if (!column || !column.Expression || !column.Expression.SourceRef) return false;

  const sourceRef = column.Expression.SourceRef;
  if (sourceRef.Entity !== "bh products" || column.Property !== "ext_id") return false;

  delete sourceRef.Source;
  sourceRef.Entity = "bh orders_items";
  column.Property = "product_id";
  return true;
}

function patchVisualContainer(vc) {
  const config = JSON.parse(vc.config);
  if (config.name !== targetVisualName) return null;

  const singleVisual = config.singleVisual;
  if (!singleVisual || singleVisual.visualType !== "pivotTable") {
    throw new Error(`Target visual ${targetVisualName} is not a pivotTable.`);
  }

  let changes = 0;

  const rows = singleVisual.projections && singleVisual.projections.Rows;
  if (!Array.isArray(rows)) throw new Error("Target visual has no Rows projection.");
  for (const row of rows) {
    if (row.queryRef === oldQueryRef) {
      row.queryRef = newQueryRef;
      changes++;
    }
  }

  const query = singleVisual.prototypeQuery;
  if (!query || !Array.isArray(query.Select)) throw new Error("Target visual has no prototype query.");

  for (const select of query.Select) {
    if (select.Name === oldQueryRef && select.Column) {
      select.Column.Expression.SourceRef.Source = "b1";
      delete select.Column.Expression.SourceRef.Entity;
      select.Column.Property = "product_id";
      select.Name = newQueryRef;
      select.NativeReferenceName = productDisplayName;
      changes++;
    } else if (select.Name === newQueryRef && select.NativeReferenceName !== productDisplayName) {
      select.NativeReferenceName = productDisplayName;
      changes++;
    }
  }

  if (Array.isArray(query.From)) {
    const before = query.From.length;
    query.From = query.From.filter((source) => !(source.Name === "b" && source.Entity === "bh products"));
    changes += before - query.From.length;
  }

  if (Array.isArray(singleVisual.expansionStates)) {
    for (const state of singleVisual.expansionStates) {
      for (const level of state.levels || []) {
        if (Array.isArray(level.queryRefs)) {
          for (let i = 0; i < level.queryRefs.length; i++) {
            if (level.queryRefs[i] === oldQueryRef) {
              level.queryRefs[i] = newQueryRef;
              changes++;
            }
          }
        }
        for (const key of level.identityKeys || []) {
          if (patchColumnByEntity(key.Column)) changes++;
        }
      }
    }
  }

  if (!singleVisual.columnProperties) singleVisual.columnProperties = {};
  if (singleVisual.columnProperties[oldQueryRef]) {
    singleVisual.columnProperties[newQueryRef] = singleVisual.columnProperties[oldQueryRef];
    singleVisual.columnProperties[newQueryRef].displayName = productDisplayName;
    delete singleVisual.columnProperties[oldQueryRef];
    changes++;
  } else if (!singleVisual.columnProperties[newQueryRef]) {
    singleVisual.columnProperties[newQueryRef] = { displayName: productDisplayName };
    changes++;
  } else if (singleVisual.columnProperties[newQueryRef].displayName !== productDisplayName) {
    singleVisual.columnProperties[newQueryRef].displayName = productDisplayName;
    changes++;
  }

  const filters = JSON.parse(vc.filters || "[]");
  for (const filter of filters) {
    if (patchColumnByEntity(filter.expression && filter.expression.Column)) changes++;
  }
  vc.filters = JSON.stringify(filters);

  vc.config = JSON.stringify(config);
  return changes;
}

function assertNoOldFieldInTarget(layout) {
  for (const section of layout.sections || []) {
    for (const vc of section.visualContainers || []) {
      const config = JSON.parse(vc.config);
      if (config.name !== targetVisualName) continue;

      const serialized = JSON.stringify(config) + (vc.filters || "");
      if (serialized.includes(oldQueryRef) || serialized.includes('"Entity":"bh products"')) {
        throw new Error(`Target visual still references ${oldQueryRef} or bh products.`);
      }
      return;
    }
  }
  throw new Error(`Target visual not found: ${targetVisualName}`);
}

const layout = readLayout(layoutPath);
let patched = 0;
let targetFound = false;

for (const section of layout.sections || []) {
  for (const vc of section.visualContainers || []) {
    const changes = patchVisualContainer(vc);
    if (changes !== null) {
      targetFound = true;
      patched += changes;
    }
  }
}

if (!targetFound) throw new Error(`Target visual not found: ${targetVisualName}`);

assertNoOldFieldInTarget(layout);
writeLayout(layoutPath, layout);

if (patched === 0) {
  console.log(`Already patched: ${layoutPath}`);
} else {
  console.log(`Patched ${patched} references in ${layoutPath}`);
}
