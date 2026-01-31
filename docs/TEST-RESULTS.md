# Browser Layout Engine Test Results

## Test Suites Run

### Acid1-style Test
- **Status**: ✅ PASS
- Three colored boxes stacked correctly with border

### Comprehensive CSS Tests

#### Box Model
| Test | Status | Notes |
|------|--------|-------|
| box-sizing | ✅ PASS | content-box vs border-box working |
| margin-collapse | ⚠️ PARTIAL | Margins not collapsing (30px gap = 30px, should collapse 20+30 to 30) |

#### Floats
| Test | Status | Notes |
|------|--------|-------|
| float-left | ✅ PASS | Text wraps around left float |
| float-right | ✅ PASS | Text wraps around right float |
| clear-both | ✅ PASS | Element clears both floats |

#### Tables
| Test | Status | Notes |
|------|--------|-------|
| basic-table | ✅ PASS | 2x2 table with borders |
| table-width | ✅ PASS | Table respects width property |

#### Positioning
| Test | Status | Notes |
|------|--------|-------|
| relative | ✅ PASS | Element offset by top/left |
| absolute-nested | ✅ PASS | Absolute positioned in relative container |

#### Flexbox
| Test | Status | Notes |
|------|--------|-------|
| flex-order | ✅ PASS | Items reordered by order property |
| flex-align-self | ✅ PASS | Individual item alignment |
| flex-space-between | ✅ PASS | Items distributed with space between |
| flex-column | ✅ PASS | Vertical flex layout |
| flex-wrap | ✅ PASS | Items wrap to next line |
| flex-grow | ✅ PASS | Item grows to fill space |
| align-items center | ✅ PASS | Items centered vertically |
| justify-content | ✅ PASS | Items centered/distributed horizontally |

#### Selectors
| Test | Status | Notes |
|------|--------|-------|
| compound (.a.b) | ✅ PASS | Multiple classes in selector |
| descendant (div p) | ✅ PASS | Nested element selection |
| child (div > p) | ✅ PASS | Direct child selection |
| :not() | ✅ PASS | Negation selector |
| :first-child | ✅ PASS | First child pseudo-class |
| :last-child | ✅ PASS | Last child pseudo-class |
| :nth-child | ✅ PASS | Nth child selection |
| attribute [attr] | ✅ PASS | Attribute selectors |

#### Visual
| Test | Status | Notes |
|------|--------|-------|
| border-radius | ✅ PASS | Rounded corners |
| backgrounds | ✅ PASS | Solid colors, gradients |
| borders | ✅ PASS | Solid, dashed, dotted styles |

## Known Issues

### Not Implemented / Broken
1. **margin: auto centering** - Requires storing auto value, not just pixels
2. **Input elements** - Render as 0x0 (need default styles)
3. **text-transform** - Not applied during rendering
4. **Margin collapsing** - Adjacent vertical margins don't collapse

## Fixed in This Session
1. Absolute positioning shrink-to-fit
2. Compound class selectors (.btn.primary)
3. Percentage widths
4. Flex column height calculation
5. align-items: center in fixed-height containers

## Test Files
- `test-acid1.fsx` - Basic box model
- `test-comprehensive.fsx` - Full CSS feature coverage
- `test-debug-visual.fsx` - Visual debugging (8 tests)
- `test-debug-more.fsx` - Additional tests (8 tests)
- `test-debug-edge-cases.fsx` - Edge cases (12 tests)
- `test-debug-advanced.fsx` - Advanced features (12 tests)
