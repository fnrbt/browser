// Run each function hot independently (scripts/check_b4_tiering.py). The
// backedge case calls the function just once: a next-call patch cannot pass.
function bump(x) {
    return (x + 3) ^ 5;
}
function accumulate(state, n) {
    var total = 17;
    state.entries = state.entries + 1;
    for (var i = 0; i < n; i++) {
        state.steps = state.steps + 1;
        if ((i & 3) === 2) continue;
        total = (total + i) | 0;
    }
    state.exits = state.exits + 1;
    return total + 11;
}
var checksum = 0;
for (var i = 0; i < 2000; i++) checksum += bump(i);
// After publication the JS call contract still pads missing arguments and
// ignores extras. These calls must target the same function object.
if (bump() !== 5 || bump(7, 999) !== 15) throw new Error('promoted call arity');
var state = {entries: 0, steps: 0, exits: 0};
var total = accumulate(state, 8192);
console.log('tier-result:' + checksum + ':' + total + ':' + state.entries + ':' + state.steps + ':' + state.exits);
