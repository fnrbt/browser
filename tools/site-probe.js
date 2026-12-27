(function () {
    const a = document.activeElement, b = document.body;
    const focus = !a || a === b || a === document.documentElement ? null : [
        a.tagName, a.id || '', a.getAttribute('href') || '', a.getAttribute('name') || '',
        a.getAttribute('aria-label') || '', (a.textContent || '').trim().slice(0, 64)
    ];
    return JSON.stringify({title:document.title, focus:focus, ready:document.readyState,
        scroll:window.scrollY, height:document.documentElement.scrollHeight,
        width:window.innerWidth, links:document.querySelectorAll('a[href]').length,
        chars:b ? b.textContent.length : 0});
})()
