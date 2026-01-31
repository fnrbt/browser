# HTML Table Implementation Plan

## Overview

Implement full HTML table support with CSS table layout algorithm, including all table elements, cell spanning, border models, and styling.

## Table Elements to Support

### Core Structure
- `<table>` - Table container
- `<tr>` - Table row
- `<td>` - Table data cell
- `<th>` - Table header cell

### Grouping Elements
- `<thead>` - Table header group
- `<tbody>` - Table body group
- `<tfoot>` - Table footer group

### Column Elements
- `<col>` - Column definition
- `<colgroup>` - Column group

### Caption
- `<caption>` - Table caption

## Table Layout Algorithm

### Phase 1: Basic Table Layout (4-6 hours)

**Goal**: Render simple tables with automatic column sizing

**Steps**:

1. **Parse table elements** (HtmlParser.fs)
   - Add table elements to element type
   - Handle nested structure (table → tr → td)

2. **Table display types** (Style.fs)
   - Add `Display` variants: Table, TableRow, TableCell, TableHeaderCell
   - Add TableRowGroup, TableHeaderGroup, TableFooterGroup

3. **Table layout algorithm** (Layout.fs or new TableLayout.fs)
   ```fsharp
   type TableLayout = {
       Rows: TableRow list
       ColumnWidths: float list
       TotalWidth: float
       TotalHeight: float
   }

   type TableRow = {
       Cells: TableCell list
       Height: float
   }

   type TableCell = {
       Content: LayoutBox
       Width: float
       Height: float
       ColSpan: int
       RowSpan: int
   }
   ```

4. **Column width calculation**
   - Auto: Distribute available width based on content
   - Fixed: Use specified width
   - Percentage: Calculate from table width
   - Algorithm:
     1. Measure minimum content width for each cell
     2. Measure maximum content width for each cell
     3. Distribute available width proportionally
     4. Handle colspan cells in second pass

5. **Row height calculation**
   - Auto: Maximum cell height in row
   - Fixed: Use specified height
   - Handle rowspan cells

**Test**: `test-table-basic.fsx`
- Simple 3x3 table
- Text content in cells
- Auto-sized columns

---

### Phase 2: Cell Spanning (2-3 hours)

**Goal**: Support colspan and rowspan attributes

**Implementation**:

1. **Parse span attributes** (HtmlParser.fs)
   ```fsharp
   type TableCellElement = {
       Tag: string  // "td" or "th"
       ColSpan: int
       RowSpan: int
       Attrs: (string * string) list
       Children: Node list
   }
   ```

2. **Colspan handling**
   - Cell occupies multiple columns
   - Adjust column width calculation to account for spanning
   - Skip cells in layout grid that are occupied by span

3. **Rowspan handling**
   - Cell occupies multiple rows
   - Track occupied cells in grid
   - Adjust row height to accommodate spanning cells

4. **Grid tracking**
   ```fsharp
   type CellPosition = {
       Row: int
       Col: int
       ColSpan: int
       RowSpan: int
       Cell: TableCell
   }

   // Track which grid positions are occupied
   type TableGrid = Map<(int * int), CellPosition>
   ```

**Test**: `test-table-spanning.fsx`
- Table with colspan cells
- Table with rowspan cells
- Combined colspan + rowspan

---

### Phase 3: Border Models (3-4 hours)

**Goal**: Implement border-collapse and border-spacing

**CSS Properties**:

```css
border-collapse: separate | collapse;
border-spacing: <length> <length>?;  /* horizontal vertical */
```

1. **Separate borders** (default)
   - Each cell has its own border
   - Gaps between cells controlled by border-spacing
   - Simpler rendering

2. **Collapsed borders**
   - Adjacent cells share borders
   - Border conflict resolution:
     - Priority: hidden > double > solid > dashed > dotted > none
     - Width: Wider border wins
     - Color: Top/left wins over bottom/right

3. **Border rendering**
   - Draw cell borders in Paint.fs
   - Handle border collapse conflicts
   - Clip overlapping borders correctly

**Test**: `test-table-borders.fsx`
- Separate borders with spacing
- Collapsed borders
- Mixed border styles/widths

---

### Phase 4: Table Styling (2-3 hours)

**Goal**: Support table-specific CSS properties

**Properties**:

```css
/* Table-specific */
table-layout: auto | fixed;
empty-cells: show | hide;
caption-side: top | bottom;

/* Cell alignment */
vertical-align: top | middle | bottom | baseline;
text-align: left | center | right;

/* Cell sizing */
width: <length>;
height: <length>;
```

1. **table-layout: fixed**
   - First row determines column widths
   - Faster rendering, predictable
   - No need to scan all cells

2. **table-layout: auto** (default)
   - Calculate based on content
   - More flexible, slower

3. **vertical-align**
   - Align cell content vertically
   - Already have TextAlign for horizontal

4. **empty-cells**
   - show: Draw borders for empty cells
   - hide: Skip empty cells in collapsed mode

**Test**: `test-table-styling.fsx`
- Fixed layout table
- Auto layout table
- Vertical alignment variations
- Caption positioning

---

### Phase 5: Column Groups (2-3 hours)

**Goal**: Support `<col>` and `<colgroup>` for column-wide styling

**Implementation**:

1. **Parse column elements**
   ```html
   <table>
     <colgroup>
       <col style="width: 100px;">
       <col style="background: #f0f0f0;">
       <col span="2" style="width: 50px;">
     </colgroup>
     <tr>...</tr>
   </table>
   ```

2. **Apply column styles**
   - Column styles have lower specificity than cell styles
   - Affects all cells in that column
   - Properties: width, background, border, visibility

3. **Column span attribute**
   - `<col span="3">` applies to 3 columns
   - Simplifies repetitive column styling

**Test**: `test-table-columns.fsx`
- Column-specific backgrounds
- Column-specific widths
- Colgroup styling

---

### Phase 6: Advanced Features (3-4 hours)

**Goal**: Handle edge cases and advanced table features

1. **Nested tables**
   - Tables inside table cells
   - Recursive layout calculation

2. **Mixed content**
   - Text nodes between table elements
   - Implicit tbody creation
   - Anonymous table objects

3. **Table caption**
   - Render above or below table
   - Centered by default
   - Full-width

4. **Thead/tbody/tfoot ordering**
   - Visual order: thead → tbody → tfoot
   - DOM order can differ
   - Tfoot can appear before tbody in HTML

5. **Overflow handling**
   - Large tables with scrolling
   - Clipped table content

**Test**: `test-table-advanced.fsx`
- Nested tables
- Caption placement
- Thead/tfoot ordering
- Scrolling large table

---

## Implementation Checklist

### Files to Modify

| File | Changes | Purpose |
|------|---------|---------|
| `Dom.fs` | Add table element types | Table DOM nodes |
| `HtmlParser.fs` | Parse table tags, colspan/rowspan | HTML parsing |
| `Style.fs` | Add table display types | Table styles |
| `Cascade.fs` | Parse table CSS properties | border-collapse, table-layout |
| `Layout.fs` or `TableLayout.fs` | NEW table layout algorithm | Grid-based layout |
| `Paint.fs` | Table border rendering | Collapsed borders |

### New Files

| File | Purpose | Lines |
|------|---------|-------|
| `TableLayout.fs` | Table layout algorithm | ~400 |

---

## CSS Properties to Implement

### Table Container
```css
display: table;
table-layout: auto | fixed;
border-collapse: separate | collapse;
border-spacing: <length> <length>?;
empty-cells: show | hide;
caption-side: top | bottom;
```

### Table Rows
```css
display: table-row;
vertical-align: top | middle | bottom | baseline;
```

### Table Cells
```css
display: table-cell;
vertical-align: top | middle | bottom | baseline;
text-align: left | center | right;
width: <length>;
height: <length>;
padding: <length>;
```

### Table Groups
```css
display: table-header-group;
display: table-row-group;
display: table-footer-group;
display: table-column-group;
display: table-column;
display: table-caption;
```

---

## Testing Strategy

### Test Progression

1. **test-table-basic.fsx** - Simple 3x3 grid
2. **test-table-content.fsx** - Mixed content types (text, images, nested divs)
3. **test-table-spanning.fsx** - Colspan and rowspan
4. **test-table-borders.fsx** - Border models
5. **test-table-styling.fsx** - CSS properties
6. **test-table-columns.fsx** - Column elements
7. **test-table-advanced.fsx** - Edge cases
8. **test-table-real-world.fsx** - Complex example (calendar, data table)

### Visual Verification

Compare output against:
- Firefox rendering
- Chrome rendering
- W3C table layout spec examples

---

## Example Test Cases

### Basic Table
```html
<table style="border: 1px solid black;">
  <tr>
    <th>Name</th>
    <th>Age</th>
    <th>City</th>
  </tr>
  <tr>
    <td>Alice</td>
    <td>30</td>
    <td>NYC</td>
  </tr>
  <tr>
    <td>Bob</td>
    <td>25</td>
    <td>LA</td>
  </tr>
</table>
```

### Spanning Table
```html
<table border="1">
  <tr>
    <td colspan="2">Header spans 2 columns</td>
    <td>Normal</td>
  </tr>
  <tr>
    <td rowspan="2">Tall cell</td>
    <td>A</td>
    <td>B</td>
  </tr>
  <tr>
    <td>C</td>
    <td>D</td>
  </tr>
</table>
```

### Styled Table
```html
<style>
table { border-collapse: collapse; width: 100%; }
th { background: #4CAF50; color: white; padding: 12px; }
td { padding: 8px; border: 1px solid #ddd; }
tr:nth-child(even) { background: #f2f2f2; }
</style>
<table>
  <thead>
    <tr><th>Product</th><th>Price</th><th>Stock</th></tr>
  </thead>
  <tbody>
    <tr><td>Widget</td><td>$10</td><td>50</td></tr>
    <tr><td>Gadget</td><td>$20</td><td>30</td></tr>
  </tbody>
</table>
```

---

## Implementation Time Estimates

| Phase | Features | Hours |
|-------|----------|-------|
| Phase 1 | Basic table layout | 4-6h |
| Phase 2 | Cell spanning | 2-3h |
| Phase 3 | Border models | 3-4h |
| Phase 4 | Table styling | 2-3h |
| Phase 5 | Column groups | 2-3h |
| Phase 6 | Advanced features | 3-4h |
| **Total** | | **16-23 hours** |

---

## Success Criteria

✅ Render basic tables with auto-sizing
✅ Support colspan and rowspan
✅ Implement both border models (separate/collapse)
✅ Handle all table elements (thead, tbody, tfoot, etc.)
✅ Column-wide styling with col/colgroup
✅ Proper vertical/horizontal alignment
✅ Match browser rendering for standard tables

---

## Dependencies

**Required before starting**:
- ✅ Block layout (done)
- ✅ Text layout (done)
- ✅ Border rendering (done)
- ✅ Padding/margin (done)

**No blockers** - Ready to implement!

---

## Next Steps After Tables

Once tables are complete, potential next features:
1. **List styling** - list-style-type, list-style-position, custom markers
2. **Form elements** - input, button, select rendering
3. **CSS Grid Layout** - Modern grid system
4. **Multi-column layout** - CSS columns
5. **SVG rendering** - Inline SVG support
