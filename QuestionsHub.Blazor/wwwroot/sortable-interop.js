// Sortable.js interop for Blazor
window.sortableInterop = {
    instances: {},

    // Helper: Collect full question order for a container (tour or block)
    collectQuestionOrder: function (container) {
        const items = container.querySelectorAll('.list-group-item[data-question-id]');
        const result = [];
        items.forEach(item => {
            result.push({
                questionId: parseInt(item.dataset.questionId),
                blockId: container.dataset.blockId ? parseInt(container.dataset.blockId) : null
            });
        });
        return result;
    },

    // Helper: Collect all question orders for a tour (across all blocks if any)
    collectTourQuestionOrder: function (tourId) {
        // Find all question containers for this tour
        const containers = document.querySelectorAll(`[data-tour-id="${tourId}"]`);
        const result = [];

        containers.forEach(container => {
            const items = container.querySelectorAll('.list-group-item[data-question-id]');
            const blockId = container.dataset.blockId ? parseInt(container.dataset.blockId) : null;

            items.forEach(item => {
                result.push({
                    questionId: parseInt(item.dataset.questionId),
                    blockId: blockId
                });
            });
        });

        return result;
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
    create: function (key, element, options) {
        const existing = this.instances[key];
        if (existing?.el === element) {
            return;
        }

        existing?.destroy();
        this.instances[key] = new Sortable(element, options);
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
        const element = document.getElementById(elementId);
        if (!element) {
            console.warn('Tours container not found:', elementId);
            return;
        }

        // Check if Sortable is available
        if (typeof Sortable === 'undefined') {
            console.error('SortableJS library not loaded');
            return;
        }

        this.create(elementId, element, {
            animation: 150,
            handle: '.tour-drag-handle',
            ghostClass: 'sortable-ghost',
            chosenClass: 'sortable-chosen',
            dragClass: 'sortable-drag',
            draggable: '.accordion-item',
            forceFallback: true,  // Use JS-based drag instead of native HTML5
            onEnd: function (evt) {
                // Skip if no actual movement happened
                if (evt.oldIndex === evt.newIndex) {
                    return;
                }

                const tourId = parseInt(evt.item.dataset.tourId);
                const previous = evt.item.previousElementSibling;
                const afterTourId = previous ? parseInt(previous.dataset.tourId) : null;

                window.sortableInterop.undoDrag(evt);

                window.sortableInterop.save(dotNetRef, 'OnTourMoved', tourId, afterTourId);
            }
        });
    },

    // Initialize sortable for blocks in a tour (supports dragging between tours)
    initBlocksSortable: function (elementId, tourId, dotNetRef) {
        const element = document.getElementById(elementId);
        if (!element) {
            console.warn('Blocks container not found:', elementId);
            return;
        }

        // Check if Sortable is available
        if (typeof Sortable === 'undefined') {
            console.error('SortableJS library not loaded');
            return;
        }

        const instanceKey = `blocks_${elementId}`;

        this.create(instanceKey, element, {
            group: 'blocks', // Allow dragging between tours
            animation: 150,
            handle: '.block-drag-handle',
            ghostClass: 'sortable-ghost',
            chosenClass: 'sortable-chosen',
            dragClass: 'sortable-drag',
            draggable: '.block-item',
            emptyInsertThreshold: 20,
            forceFallback: true,
            onEnd: function (evt) {
                // Skip if no actual movement happened
                if (evt.from === evt.to && evt.oldIndex === evt.newIndex) {
                    return;
                }

                const blockId = parseInt(evt.item.dataset.blockId);
                const fromTourId = parseInt(evt.from.dataset.tourId);
                const toTourId = parseInt(evt.to.dataset.tourId);
                const newIndex = evt.newIndex;

                // Collect block order for target tour - only direct children with .block-item class
                const toTourBlockIds = Array.from(evt.to.querySelectorAll(':scope > .block-item[data-block-id]'))
                    .map(el => parseInt(el.dataset.blockId));

                window.sortableInterop.undoDrag(evt);

                if (fromTourId !== toTourId) {
                    // Block moved between tours
                    window.sortableInterop.save(dotNetRef, 'OnBlockMovedBetweenTours', blockId, fromTourId, toTourId, newIndex);
                } else {
                    // Reordering within same tour
                    window.sortableInterop.save(dotNetRef, 'OnBlocksReordered', tourId, toTourBlockIds);
                }
            }
        });
    },

    // Initialize sortable for questions in a tour (without blocks)
    initQuestionsSortable: function (elementId, tourId, dotNetRef) {
        const element = document.getElementById(elementId);
        if (!element) {
            console.warn('Questions container not found:', elementId);
            return;
        }

        // Check if Sortable is available
        if (typeof Sortable === 'undefined') {
            console.error('SortableJS library not loaded');
            return;
        }

        const instanceKey = `questions_${elementId}`;

        this.create(instanceKey, element, {
            group: 'questions', // Allow dragging between tours/blocks
            animation: 150,
            handle: '.question-drag-handle',
            ghostClass: 'sortable-ghost',
            chosenClass: 'sortable-chosen',
            dragClass: 'sortable-drag',
            draggable: '.list-group-item[data-question-id]',
            filter: '.text-muted', // Exclude placeholder items
            emptyInsertThreshold: 20,
            forceFallback: true,
            onAdd: function (evt) {
                // Remove placeholder if it exists when an item is added
                const placeholder = element.querySelector('.list-group-item.text-muted');
                if (placeholder) {
                    placeholder.style.display = 'none';
                }
            },
            onEnd: function (evt) {
                // Only process if dragging an actual question (has data-question-id)
                if (!evt.item.dataset.questionId) return;

                // Get source and target tour IDs
                const fromTourId = parseInt(evt.from.dataset.tourId);
                const toTourId = parseInt(evt.to.dataset.tourId);

                // Collect full question order for affected tour(s)
                const toTourOrder = window.sortableInterop.collectTourQuestionOrder(toTourId);

                // If moving between tours, also collect source tour order
                let fromTourOrder = null;
                if (fromTourId !== toTourId) {
                    fromTourOrder = window.sortableInterop.collectTourQuestionOrder(fromTourId);
                }

                window.sortableInterop.undoDrag(evt);

                // Send full order to .NET
                window.sortableInterop.save(dotNetRef, 'OnTourQuestionsReordered', toTourId, toTourOrder, fromTourId, fromTourOrder);
            }
        });
    },

    // Initialize sortable for questions in a block
    initBlockQuestionsSortable: function (elementId, tourId, blockId, dotNetRef) {
        const element = document.getElementById(elementId);
        if (!element) {
            console.warn('Block questions container not found:', elementId);
            return;
        }

        // Check if Sortable is available
        if (typeof Sortable === 'undefined') {
            console.error('SortableJS library not loaded');
            return;
        }

        const instanceKey = `blockquestions_${elementId}`;

        this.create(instanceKey, element, {
            group: 'questions', // Same group allows dragging between blocks and tours
            animation: 150,
            handle: '.question-drag-handle',
            ghostClass: 'sortable-ghost',
            chosenClass: 'sortable-chosen',
            dragClass: 'sortable-drag',
            draggable: '.list-group-item[data-question-id]',
            filter: '.text-muted', // Exclude placeholder items
            emptyInsertThreshold: 20, // Larger threshold for dropping into empty containers
            forceFallback: true,
            onAdd: function (evt) {
                // Remove placeholder if it exists when an item is added
                const placeholder = element.querySelector('.list-group-item.text-muted');
                if (placeholder) {
                    placeholder.style.display = 'none';
                }
            },
            onEnd: function (evt) {
                // Only process if dragging an actual question (has data-question-id)
                if (!evt.item.dataset.questionId) return;

                // Get source and target tour IDs
                const fromTourId = parseInt(evt.from.dataset.tourId);
                const toTourId = parseInt(evt.to.dataset.tourId);

                // Collect full question order for affected tour(s)
                const toTourOrder = window.sortableInterop.collectTourQuestionOrder(toTourId);

                // If moving between tours, also collect source tour order
                let fromTourOrder = null;
                if (fromTourId !== toTourId) {
                    fromTourOrder = window.sortableInterop.collectTourQuestionOrder(fromTourId);
                }

                window.sortableInterop.undoDrag(evt);

                // Send full order to .NET
                window.sortableInterop.save(dotNetRef, 'OnTourQuestionsReordered', toTourId, toTourOrder, fromTourId, fromTourOrder);
            }
        });
    },

    // Destroy all sortable instances
    destroyAll: function () {
        for (const key in this.instances) {
            if (this.instances[key]) {
                this.instances[key].destroy();
            }
        }
        this.instances = {};
    },

    // Destroy specific instance
    destroy: function (elementId) {
        if (this.instances[elementId]) {
            this.instances[elementId].destroy();
            delete this.instances[elementId];
        }
    }
};
