// Scroll a panel into view.
//
// Blazor gives C# no way to move the viewport, and the alternative — letting a form open below the fold —
// is what made "Add connection" look broken: the click DID work, the form appeared out of sight below it,
// and the button greyed itself because it was no longer needed. A control that looks dead while it is
// actually open is worse than one that is dead.
window.feScrollTo = function (id) {
    var el = document.getElementById(id);

    if (el && el.scrollIntoView) {
        el.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
};
