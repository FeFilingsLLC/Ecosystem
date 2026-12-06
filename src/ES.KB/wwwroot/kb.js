// Insert text where the caret is in a textarea, and hand the new value back so Blazor's
// @bind stays in step with what the user now sees. A textarea's selection is invisible to
// Blazor, so this is the one thing that has to be done in the browser.
window.kbInsertAtCursor = (selector, text) => {
    const el = document.querySelector(selector);
    if (!el) return null;
    const start = el.selectionStart ?? el.value.length;
    const end = el.selectionEnd ?? el.value.length;
    el.value = el.value.slice(0, start) + text + el.value.slice(end);
    el.selectionStart = el.selectionEnd = start + text.length;
    el.focus();
    return el.value;
};
