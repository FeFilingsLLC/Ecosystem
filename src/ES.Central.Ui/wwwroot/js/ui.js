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

// Routine grid drag/drop.
//
// The drop zone is a group section with data-group-drop="<name>" (or data-group-ungrouped="true" for the
// Ungrouped grid); the draggable thing is a routine card with data-routine-id="<id>". Delegation on document
// means rerendering the list never leaves stale listeners behind. The page receives one callback and handles
// the manager call itself.
window.feRoutineDnd = function () {
    var attachedRef = null;
    var draggingId = null;

    function dropZone(target) {
        return target && target.closest
            ? target.closest('[data-group-drop], [data-group-ungrouped]')
            : null;
    }

    function zoneName(zone) {
        if (!zone) return null;
        if (zone.hasAttribute('data-group-ungrouped')) return '';
        return zone.getAttribute('data-group-drop') || '';
    }

    function clearDropTargets() {
        document.querySelectorAll('.routine-group.drop-target').forEach(function (el) {
            el.classList.remove('drop-target');
        });
    }

    function onDragStart(e) {
        var card = e.target && e.target.closest ? e.target.closest('[data-routine-id]') : null;
        if (!card) return;

        draggingId = card.getAttribute('data-routine-id');
        card.classList.add('dragging');

        if (e.dataTransfer) {
            e.dataTransfer.setData('text/plain', draggingId);
            e.dataTransfer.effectAllowed = 'move';
        }
    }

    function onDragEnd(e) {
        var card = e.target && e.target.closest ? e.target.closest('[data-routine-id]') : null;
        if (card) card.classList.remove('dragging');
        clearDropTargets();
        draggingId = null;
    }

    function onDragOver(e) {
        var zone = dropZone(e.target);
        if (!zone) return;

        e.preventDefault();
        if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';

        document.querySelectorAll('.routine-group.drop-target').forEach(function (el) {
            if (el !== zone) el.classList.remove('drop-target');
        });
        zone.classList.add('drop-target');
    }

    function onDragLeave(e) {
        var zone = dropZone(e.target);
        if (!zone) return;
        if (!e.relatedTarget || !zone.contains(e.relatedTarget))
            zone.classList.remove('drop-target');
    }

    function onDrop(e) {
        var zone = dropZone(e.target);
        if (!zone) return;

        e.preventDefault();
        var id = (e.dataTransfer && e.dataTransfer.getData('text/plain')) || draggingId;
        var group = zoneName(zone);

        clearDropTargets();
        draggingId = null;

        if (id && group !== null && attachedRef) {
            attachedRef.invokeMethodAsync('OnRoutineDropped', id, group);
        }
    }

    function attach(dotNetRef) {
        detach();
        attachedRef = dotNetRef;

        document.addEventListener('dragstart', onDragStart, true);
        document.addEventListener('dragend', onDragEnd, true);
        document.addEventListener('dragover', onDragOver, true);
        document.addEventListener('dragleave', onDragLeave, true);
        document.addEventListener('drop', onDrop, true);
    }

    function detach() {
        document.removeEventListener('dragstart', onDragStart, true);
        document.removeEventListener('dragend', onDragEnd, true);
        document.removeEventListener('dragover', onDragOver, true);
        document.removeEventListener('dragleave', onDragLeave, true);
        document.removeEventListener('drop', onDrop, true);
        clearDropTargets();
        attachedRef = null;
        draggingId = null;
    }

    return { attach: attach, detach: detach };
}();
