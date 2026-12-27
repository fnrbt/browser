// Re-query after each PumpFrame: hydration can replace the control. Only the
// page changes state. Observe both the handler's result and the rendered panel.
(function (site, phase) {
    function laidOut(node) {
        if (!node) return false;
        const rect = node.getBoundingClientRect();
        return rect.width > 0 && rect.height > 0;
    }

    // "interactive" can precede the publisher's DOMContentLoaded handler.
    if (document.readyState !== 'complete') return 'waiting for document completion';
    let button, open, closed;
    if (site === 'github') {
        const readme = document.querySelectorAll('a[href="/torvalds/linux/blob/master/README"]');
        if (!Array.prototype.some.call(readme, laidOut)) return 'missing rendered Linux README row';
        button = document.querySelector('button[data-telemetry-action="global.marketing_navigation.toggle_dropdown"]');
        if (!laidOut(button) || button.textContent.trim() !== 'Products') return 'missing Products button';
        const panel = document.getElementById(button.getAttribute('aria-controls'));
        if (!panel) return 'missing Products panel';
        const expanded = button.getAttribute('aria-expanded');
        const visibility = getComputedStyle(panel).visibility;
        open = expanded === 'true' && visibility === 'visible' && laidOut(panel) &&
            laidOut(panel.querySelector('a[href="https://github.com/features/copilot"]'));
        closed = expanded === 'false' && visibility === 'hidden';
        if (!open && !closed) return 'Products expanded=' + expanded + ' visibility=' + visibility;
    } else {
        const headlines = document.querySelectorAll('#news h3.card-headline');
        if (!headlines.length || !laidOut(headlines[0]) || !headlines[0].textContent.trim())
            return 'missing rendered news headline';
        button = document.getElementById('header-veggie-burger');
        const panel = document.getElementById('header-expanded-menu');
        const news = document.getElementById('News-button');
        const input = document.getElementById('header-nav-input-checkbox');
        if (!laidOut(button) || !panel || !news || !input) return 'missing Guardian navigation';
        // A native label click alone can toggle checked. These other attributes
        // are updated by the publisher's DOMContentLoaded listener.
        const expanded = news.getAttribute('aria-expanded');
        const active = document.body.classList.contains('nav-is-open');
        // At desktop width the contents are absolutely positioned. Their
        // wrapper has zero height even when the menu is fully visible.
        const menu = panel.querySelector('ul[role="menubar"]');
        if (!menu) return 'missing Guardian menu columns';
        const display = getComputedStyle(panel).display;
        open = input.checked && active && expanded === 'true' && display === 'block' && laidOut(menu);
        closed = !input.checked && !active && display === 'none' && !laidOut(menu) &&
            (phase === 'start' || expanded === 'false');
        if (!open && !closed) return 'Guardian checked=' + input.checked + ' expanded=' + expanded +
            ' active=' + active + ' display=' + display + ' columns=' + laidOut(menu);
    }

    if (phase === 'closing') return closed ? 'done' : 'waiting for menu to close';
    if (open) {
        if (phase === 'start') return 'menu unexpectedly open before first click';
        button.click();
        return 'closing';
    }
    // The SSR button may precede its listener. Retry only while still closed.
    button.click();
    return 'opening';
})
