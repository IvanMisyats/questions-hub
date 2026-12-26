// Sortable.js interop for Blazor: the package editor's lists of tours, blocks and questions.
// A drag tells the page what was moved and after which item it was put, never the order of a list: the page may be older than
// the database, and the server puts the item there in the order the database has.
window.sortableInterop = {
    instances: {},

    // Helper: The id (a data attribute) of the item before this one; null when it is the first. The hint that an empty list
    // shows has no id.
    previousId: function (item, name) {
        let previous = item.previousElementSibling;
        while (previous && !previous.dataset[name]) {
            previous = previous.previousElementSibling;
        }
        return previous ? parseInt(previous.dataset[name]) : null;
    },

    // Helper: Put the dragged item back where Blazor rendered it. Blazor moves its own elements when it renders the saved
    // order; a DOM it didn't make itself ends up in a wrong order. The item is taken out first: until then
    // children[oldIndex] is off by one when it was dragged up.
    undoDrag: function (evt) {
        evt.item.remove();
        evt.from.insertBefore(evt.item, evt.from.children[evt.oldIndex] ?? null);
    },

    // Helper: Make the element sortable, unless it already is. The page asks for all its lists after every save, and
    // destroying any instance breaks a drag in progress in any list: Sortable.js keeps the drag in shared variables.
    // onMove gets the event of a drag that moved something, and returns the page's method and its arguments.
    create: function (elementId, dotNetRef, options, onMove) {
        const element = document.getElementById(elementId);
        if (!element) {
            console.warn('List not found:', elementId);
            return;
        }

        // Check if Sortable is available
        if (typeof Sortable === 'undefined') {
            console.error('SortableJS library not loaded');
            return;
        }

        const existing = this.instances[elementId];
        if (existing?.el === element) {
            return;
        }

        existing?.destroy();
        this.instances[elementId] = new Sortable(element, {
            animation: 150,
            ghostClass: 'sortable-ghost',
            chosenClass: 'sortable-chosen',
            dragClass: 'sortable-drag',
            forceFallback: true,  // Use JS-based drag instead of native HTML5
            ...options,
            onEnd: evt => {
                // Skip if the item is where it was. Not by evt.newIndex: when the only item of a list is dragged out and back, it
                // counts the image under the cursor too
                if (evt.from === evt.to && evt.from.children[evt.oldIndex] === evt.item) {
                    return;
                }

                const [method, ...args] = onMove(evt);
                this.undoDrag(evt);
                this.save(dotNetRef, method, ...args);
            }
        });
    },

    // Helper: Save a move. No other drag starts until the page shows it: rendering would move the items under the drag.
    save: function (dotNetRef, method, ...args) {
        const lists = Object.values(this.instances);
        lists.forEach(sortable => sortable.option('disabled', true));

        dotNetRef.invokeMethodAsync(method, ...args)
            .finally(() => lists.forEach(sortable => sortable.option('disabled', false)));
    },

    // Initialize sortable for tours
    initToursSortable: function (elementId, dotNetRef) {
        this.create(elementId, dotNetRef, {
            handle: '.tour-drag-handle',
            draggable: '.accordion-item'
        }, evt => ['OnTourMoved', parseInt(evt.item.dataset.tourId), this.previousId(evt.item, 'tourId')]);
    },

    // Initialize sortable for blocks in a tour (supports dragging between tours)
    initBlocksSortable: function (elementId, dotNetRef) {
        this.create(elementId, dotNetRef, {
            group: 'blocks', // Allow dragging between tours
            handle: '.block-drag-handle',
            draggable: '.block-item',
            emptyInsertThreshold: 20
        }, evt => ['OnBlockMoved', parseInt(evt.item.dataset.blockId), parseInt(evt.to.dataset.tourId), this.previousId(evt.item, 'blockId')]);
    },

    // Initialize sortable for questions: of a tour without blocks, of a block, or those outside the blocks of a tour
    initQuestionsSortable: function (elementId, dotNetRef) {
        this.create(elementId, dotNetRef, {
            group: 'questions', // Allow dragging between tours/blocks
            handle: '.question-drag-handle',
            draggable: '.list-group-item[data-question-id]',
            filter: '.text-muted', // Exclude placeholder items
            emptyInsertThreshold: 20 // Larger threshold for dropping into empty containers
        }, evt => ['OnQuestionMoved', parseInt(evt.item.dataset.questionId), parseInt(evt.to.dataset.tourId),
            evt.to.dataset.blockId ? parseInt(evt.to.dataset.blockId) : null, this.previousId(evt.item, 'questionId')]);
    },

    // Destroy all sortable instances
    destroyAll: function () {
        for (const key in this.instances) {
            if (this.instances[key]) {
                this.instances[key].destroy();
            }
        }
        this.instances = {};
    }
};
