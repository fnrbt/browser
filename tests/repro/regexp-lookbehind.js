// SUSPEND_PROBE=tests/repro/regexp-lookbehind.js App --suspend-conformance-test
// Also usable as a page script. Throws on failure; on success logs "lookbehind ok".
(function () {
    function same(actual, expected, label) {
        if (actual !== expected) throw new Error(label + ': ' + actual + ' !== ' + expected);
    }

    var price = new RegExp('(?<=[$])\\d+(?:\\.\\d{2})?', 'g');
    var text = '10 $12.95 $7';
    var m = price.exec(text);
    same(m[0], '12.95', 'constructor');
    same(m.index, 4, 'match start');
    same(price.lastIndex, 9, 'match end');
    same(price.exec(text)[0], '7', 'global');
    same(price.test(text), false, 'global exhausted');
    same(price.lastIndex, 0, 'global reset');
    same('a,b\\,c,d'.split(/(?<!\\),/).join('|'), 'a|b\\,c|d', 'escaped delimiter');
    same('a:b c:b'.replace(/(?<=a:)b/g, 'B'), 'a:B c:b', 'replace');
    same('ab'.search(/(?<=a)(?=b)/), 1, 'empty match');
    var sticky = /(?<=a)b/y;
    sticky.lastIndex = 1;
    same(sticky.test('ab'), true, 'read before sticky start');
    same(sticky.lastIndex, 2, 'sticky end');

    m = /(?<=([ab]+)([bc]+))$/.exec('abc');
    same(m[1], 'a', 'reverse greedy left');
    same(m[2], 'bc', 'reverse greedy right');
    same(/(?<=(?<word>\w)+)!/.exec('abcd!').groups.word, 'a', 'leftmost iteration');
    same(/(?<=((?:ab|b){2}))c/.exec('ababc')[1], 'abab', 'repeat alternation');
    same(/(?<=((?:ab|b){0,2}?))c/.exec('ababc')[1], '', 'lazy lower bound');
    same(/(?<=([ab]+))c\1/.test('abcb'), false, 'atomic assertion');
    same(/(?<=\k<key>(?<key>\w+))!/.exec('abab!').groups.key, 'ab', 'reverse named reference');
    same(/(?<=\1(\w+))!/.exec('abab!')[1], 'ab', 'reverse backreference');
    same(/(?<=\1(\w))!/i.exec('aA!')[1], 'A', 'case-insensitive backreference');
    same(/(?<=(\w+)\1)!/.exec('ab!')[1], 'ab', 'not-yet-matched reference');
    same(/(?<=a(?=([bc]{2}(?<!a{2}))d)\w{3})e/.exec('abcde')[1], 'bc', 'nested direction');
    same(/(?<!(a|bc))x/.exec('bcx_x')[1], undefined, 'negative capture');
    m = /(?<=((a)|(b))+)c/.exec('abc');
    same(m[2], 'a', 'repeat capture');
    same(m[3], undefined, 'repeat clears skipped capture');
    same(/(?<=(a?)*)b/.exec('aaab')[1], 'a', 'no empty final iteration');
    same(/(?<=(a?)*)b/.exec('b')[1], undefined, 'zero iterations');
    same(/(?<=(?:)*)b/.test('b'), true, 'empty noncapturing group');
    same(/(?<=a(?=b))b|c/.test('ab'), true, 'outer alternation');
    same(/(?<=^abc)d/m.test('x\r abcd'), false, 'multiline not adjacent');
    same(/(?<=^abc)d/m.test('x\rabcd'), true, 'multiline anchor');
    same(/(?<=\u1234\.)x/.test('\u1234.x'), true, 'multibyte literal');
    same(/(?<=[)])\{/.test('){'), true, 'literal delimiters');
    var error;
    try { new RegExp('(?<!a){1,2}'); } catch (e) { error = e.name; }
    same(error, 'SyntaxError', 'quantified assertion');
    if (typeof log === 'function') log('lookbehind ok');
    else console.log('lookbehind ok');
})();
