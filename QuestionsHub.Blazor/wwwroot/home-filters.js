/**
 * Home page filters - handles search, editor dropdown, sorting, and dynamic content loading.
 * The list itself (its header, the cards and the pager) is always rendered by the server, in PackageList.razor:
 * a change of a filter or of the page fetches it as an HTML fragment and puts it into #package-list.
 * Updates browser URL with history.pushState for shareable links.
 */
(function () {
    'use strict';

    const DEBOUNCE_MS = 300;
    const LIST_URL = '/api/packages/list';
    const ICONS_SVG = window.__iconsSvgUrl || '/icons.svg';
    const EDITORS_API_URL = '/api/packages/editors';
    const TAG_PAGE_SIZE = 10;

    // State
    let state = {
        search: null,
        editorId: null,
        editorName: 'Всі редактори',
        tagId: null,
        tagName: '',
        type: 'Www',
        sort: 'PublicationDate',
        dir: 'Desc',
        page: 1
    };

    let visibleTagCount = TAG_PAGE_SIZE;
    let totalTags = 0;

    let searchDebounceTimer = null;
    let editorSearchDebounceTimer = null;
    let lastRequest = 0; // the number of the newest list request; the answers to older ones are dropped

    /**
     * Initializes the home page filters (once, when the page has loaded).
     */
    function init() {
        // Only initialize if the home page elements exist
        const pageState = document.getElementById('page-state');
        if (!pageState) return;

        loadInitialState();

        // Set up event listeners
        setupSearchInput();
        setupEditorDropdown();
        setupSortControls();
        setupMobileToggle();
        setupPaginationLinks();
        setupResetFiltersButton();
        setupTagButtons();
        setupTagExpandButton();
        setupPackageCardClicks();
        updateTagVisibility();

        // The first history entry needs its state too, or "back" to it changes the address and not the list
        history.replaceState({ ...state }, '');

        // Handle browser back/forward
        window.addEventListener('popstate', handlePopState);
    }

    /**
     * Loads initial state from server-rendered hidden div.
     */
    function loadInitialState() {
        const pageState = document.getElementById('page-state');
        if (pageState) {
            state.search = pageState.dataset.search || null;
            state.editorId = pageState.dataset.editorId ? parseInt(pageState.dataset.editorId) : null;
            state.editorName = pageState.dataset.editorName || 'Всі редактори';
            state.tagId = pageState.dataset.tagId ? parseInt(pageState.dataset.tagId) : null;
            state.tagName = pageState.dataset.tagName || '';
            state.type = pageState.dataset.type || 'Www';
            const section = document.getElementById('popular-tags-section');
            totalTags = section ? parseInt(section.dataset.totalTags) || 0 : 0;
            visibleTagCount = TAG_PAGE_SIZE;
            state.sort = pageState.dataset.sort || 'PublicationDate';
            state.dir = pageState.dataset.dir || 'Desc';
            state.page = parseInt(pageState.dataset.page) || 1;
        }
    }

    /**
     * Sets up the package search input with debounce.
     */
    function setupSearchInput() {
        const searchInput = document.getElementById('package-search');
        if (!searchInput) return;

        searchInput.addEventListener('input', function () {
            clearTimeout(searchDebounceTimer);
            const value = this.value.trim();
            searchDebounceTimer = setTimeout(() => {
                if (state.search !== (value || null)) {
                    state.search = value || null;
                    state.page = 1;
                    fetchAndRenderPackages();
                }
            }, DEBOUNCE_MS);
        });

        // Prevent form submission on Enter
        searchInput.addEventListener('keydown', function (e) {
            if (e.key === 'Enter') {
                e.preventDefault();
                clearTimeout(searchDebounceTimer);
                const value = this.value.trim();
                if (state.search !== (value || null)) {
                    state.search = value || null;
                    state.page = 1;
                    fetchAndRenderPackages();
                }
            }
        });
    }

    /**
     * Sets up the editor dropdown.
     */
    function setupEditorDropdown() {
        const editorDropdown = document.getElementById('editor-dropdown');
        if (!editorDropdown) return;
        
        const dropdownBtn = editorDropdown.querySelector('.dropdown-toggle');
        const dropdownMenu = editorDropdown.querySelector('.dropdown-menu');
        const editorSearchInput = document.getElementById('editor-search');
        const editorList = document.getElementById('editor-list');

        if (!dropdownBtn || !dropdownMenu) return;

        // Toggle dropdown
        dropdownBtn.addEventListener('click', function (e) {
            e.stopPropagation();
            const isOpen = dropdownMenu.classList.contains('show');
            closeAllDropdowns();
            if (!isOpen) {
                dropdownMenu.classList.add('show');
                editorSearchInput?.focus();
                loadEditors();
            }
        });

        // Close on outside click
        document.addEventListener('click', function (e) {
            if (!editorDropdown.contains(e.target)) {
                dropdownMenu.classList.remove('show');
            }
        }, true);

        // Editor search with debounce
        editorSearchInput?.addEventListener('input', function () {
            clearTimeout(editorSearchDebounceTimer);
            editorSearchDebounceTimer = setTimeout(() => {
                loadEditors(this.value.trim());
            }, DEBOUNCE_MS);
        });

        editorSearchInput?.addEventListener('click', e => e.stopPropagation());

        // Editor selection (delegated)
        editorList?.addEventListener('click', function (e) {
            const item = e.target.closest('[data-editor-id]');
            if (item) {
                const editorId = item.dataset.editorId ? parseInt(item.dataset.editorId) : null;
                const editorName = item.dataset.editorName || 'Всі редактори';
                
                state.editorId = editorId;
                state.editorName = editorName;
                state.page = 1;
                
                // Update button text
                const btnText = dropdownBtn.querySelector('.text-truncate');
                if (btnText) btnText.textContent = editorName;
                
                dropdownMenu.classList.remove('show');
                fetchAndRenderPackages();
            }
        });
    }

    /**
     * Sets up sort controls.
     */
    function setupSortControls() {
        const sortSelect = document.getElementById('sort-select');
        const sortDirBtn = document.getElementById('sort-dir-btn');

        if (sortSelect) {
            sortSelect.addEventListener('change', function () {
                state.sort = this.value;
                state.page = 1;
                fetchAndRenderPackages();
            });
        }

        if (sortDirBtn) {
            sortDirBtn.addEventListener('click', function () {
                state.dir = state.dir === 'Desc' ? 'Asc' : 'Desc';
                state.page = 1;
                updateSortDirButton();
                fetchAndRenderPackages();
            });
        }
    }

    /**
     * Sets up mobile filter toggle.
     */
    function setupMobileToggle() {
        const filterToggle = document.getElementById('filter-toggle');
        const filterPanel = document.getElementById('filter-panel');

        if (filterToggle) {
            filterToggle.addEventListener('click', function () {
                const isExpanded = filterPanel.classList.contains('show');
                filterPanel.classList.toggle('show');
                this.setAttribute('aria-expanded', (!isExpanded).toString());
            });
        }
    }

    /**
     * Sets up pagination link interception: the links are real URLs (?page=N), loaded here via AJAX.
     * Uses document-level delegation so it survives container removal/recreation.
     */
    function setupPaginationLinks() {
        document.addEventListener('click', function (e) {
            if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return; // opening in a new tab or window
            const link = e.target.closest('#pagination-container a.pagination-btn');
            if (link && !link.classList.contains('disabled')) {
                e.preventDefault();
                e.stopPropagation();
                const pageAttr = link.dataset.page;
                if (pageAttr) {
                    const page = parseInt(pageAttr, 10);
                    if (page && page !== state.page) {
                        state.page = page;
                        fetchAndRenderPackages();
                        // Scroll to top of packages
                        document.getElementById('packages-section')?.scrollIntoView({ behavior: 'smooth' });
                    }
                }
            }
        }, true);
    }

    /**
     * Sets up reset filters button.
     * Uses delegated event on document to handle dynamically added buttons.
     */
    function setupResetFiltersButton() {
        document.addEventListener('click', function (e) {
            if (e.target.closest('#reset-filters-btn')) {
                e.preventDefault();
                clearTimeout(searchDebounceTimer); // a text typed just before must not come back
                state.search = null;
                state.editorId = null;
                state.editorName = 'Всі редактори';
                state.tagId = null;
                state.tagName = '';
                state.page = 1;
                
                const searchInput = document.getElementById('package-search');
                if (searchInput) searchInput.value = '';
                updateEditorDropdownButton();
                updateTagButtons();
                
                fetchAndRenderPackages();
            }
        });
    }

    /**
     * Handles browser back/forward navigation.
     */
    function handlePopState(e) {
        if (e.state) {
            clearTimeout(searchDebounceTimer); // a text typed just before must not come back
            state = { ...state, ...e.state };
            updateUIFromState();
            fetchAndRenderPackages(false); // Don't push state again
        }
    }

    /**
     * Fetches the list for the current state and shows it. A change made while a request is running
     * starts another one, and only the newest answer (or failure) counts.
     */
    async function fetchAndRenderPackages(pushHistory = true) {
        const request = ++lastRequest;
        const url = buildBrowserUrl();

        showLoadingState();

        let list;
        try {
            // The query string of the page's own address: the server reads both in the same way
            const response = await fetch(LIST_URL + url.slice(1));
            if (!response.ok) throw new Error('Failed to fetch packages: ' + response.status);
            list = parseList(await response.text());
        } catch (error) {
            if (request !== lastRequest) return;
            console.error('Error fetching packages:', error);
            showErrorState(url);
            return;
        }

        if (request !== lastRequest) return;

        const container = document.getElementById('package-list');
        container.textContent = '';
        container.appendChild(list); // date-formatter.js notices the new cards and fills in their dates
        updatePageState();

        // The address stays the same when a filter was switched on and off again during a request
        if (pushHistory && url !== location.pathname + location.search) {
            history.pushState({ ...state }, '', url);
        }
    }

    /**
     * Parses the list fragment; any other answer (an error page, a proxy's page) is a failure.
     */
    function parseList(html) {
        const template = document.createElement('template');
        template.innerHTML = html;
        if (!template.content.querySelector('#packages-section')) throw new Error('The answer is not a package list');
        return template.content;
    }

    /**
     * Updates the hidden page state div.
     */
    function updatePageState() {
        const pageState = document.getElementById('page-state');
        if (!pageState) return;

        pageState.dataset.search = state.search || '';
        pageState.dataset.editorId = state.editorId || '';
        pageState.dataset.editorName = state.editorName;
        pageState.dataset.tagId = state.tagId || '';
        pageState.dataset.tagName = state.tagName;
        pageState.dataset.type = state.type;
        pageState.dataset.sort = state.sort;
        pageState.dataset.dir = state.dir;
        pageState.dataset.page = state.page;
    }

    /**
     * Builds the browser URL of the current filters and page. PackageListQuery.cs reads it.
     */
    function buildBrowserUrl() {
        const params = new URLSearchParams();
        if (state.type && state.type !== 'Www') params.set('type', state.type.toLowerCase());
        if (state.search) params.set('search', state.search);
        if (state.editorId) params.set('editor', state.editorId);
        if (state.tagId) params.set('tag', state.tagId);
        if (state.sort && state.sort !== 'PublicationDate') params.set('sort', state.sort);
        if (state.dir && state.dir !== 'Desc') params.set('dir', state.dir);
        if (state.page > 1) params.set('page', state.page);

        const queryString = params.toString();
        return '/' + (queryString ? '?' + queryString : '');
    }

    /**
     * Updates UI elements from state (used after popstate).
     */
    function updateUIFromState() {
        const searchInput = document.getElementById('package-search');
        if (searchInput) searchInput.value = state.search || '';

        updateEditorDropdownButton();
        updateSortDirButton();
        updateTagButtons();
        updateTagVisibility();

        const sortSelect = document.getElementById('sort-select');
        if (sortSelect) sortSelect.value = state.sort;
    }

    /**
     * Updates editor dropdown button text.
     */
    function updateEditorDropdownButton() {
        const btn = document.querySelector('#editor-dropdown .dropdown-toggle');
        const btnText = btn?.querySelector('.text-truncate');
        if (btnText) btnText.textContent = state.editorName;
    }

    /**
     * Updates sort direction button icon and title.
     */
    function updateSortDirButton() {
        const btn = document.getElementById('sort-dir-btn');
        if (!btn) return;

        const isDesc = state.dir === 'Desc';
        btn.title = isDesc ? 'Спадання' : 'Зростання';
        btn.innerHTML = `<svg class="icon" width="16" height="16"><use href="${ICONS_SVG}#i-sort-${isDesc ? 'down' : 'up'}"></use></svg>`;
    }

    /**
     * Shows loading state.
     */
    function showLoadingState() {
        const container = document.getElementById('packages-container');
        if (container) {
            container.style.opacity = '0.5';
            container.style.pointerEvents = 'none';
        }
    }

    /**
     * Shows error state, with a link to the address that failed to load.
     */
    function showErrorState(url) {
        const section = document.getElementById('packages-section');
        if (section) {
            section.innerHTML = `
                <div class="alert alert-danger">
                    Помилка завантаження пакетів. <a href="/">Спробуйте оновити сторінку</a>.
                </div>
            `;
            section.querySelector('a').href = url;
        }
    }

    /**
     * Loads editors from API and renders them in the dropdown.
     */
    async function loadEditors(searchTerm = '') {
        const editorList = document.getElementById('editor-list');
        if (!editorList) return;

        try {
            const params = new URLSearchParams();
            if (searchTerm) params.set('search', searchTerm);
            params.set('type', state.type);
            const url = `${EDITORS_API_URL}?${params.toString()}`;

            const response = await fetch(url);
            if (!response.ok) throw new Error('Failed to load editors');

            const editors = await response.json();
            renderEditorList(editors);
        } catch (error) {
            console.error('Error loading editors:', error);
            editorList.innerHTML = '<div class="dropdown-item text-muted">Помилка завантаження</div>';
        }
    }

    /**
     * Renders the editor list in the dropdown.
     */
    function renderEditorList(editors) {
        const editorList = document.getElementById('editor-list');
        if (!editorList) return;

        let html = `
            <button type="button" class="dropdown-item ${!state.editorId ? 'active' : ''}" 
                    data-editor-id="" data-editor-name="Всі редактори">
                <svg class="icon me-2" width="16" height="16">
                    <use href="${ICONS_SVG}#i-check"></use>
                </svg>
                Всі редактори
            </button>
        `;

        editors.forEach(editor => {
            const isActive = state.editorId === editor.id;
            html += `
                <button type="button" class="dropdown-item ${isActive ? 'active' : ''}" 
                        data-editor-id="${editor.id}" data-editor-name="${escapeHtml(editor.fullName)}">
                    ${escapeHtml(editor.fullName)}
                </button>
            `;
        });

        editorList.innerHTML = html;
    }

    /**
     * Sets up click handlers for interactive elements inside package cards.
     * The whole card is a link to the package page; these sub-elements intercept the click
     * (preventDefault + stopPropagation) so they can act instead of navigating there:
     *   - tag badges filter the package list by that tag;
     *   - the stats icon opens the package's results page.
     * The handler is on #package-list, which stays when its content is replaced.
     */
    function setupPackageCardClicks() {
        document.getElementById('package-list').addEventListener('click', function (e) {
            const statsEl = e.target.closest('.package-stats-link[data-package-id]');
            if (statsEl) {
                e.preventDefault();
                e.stopPropagation();
                window.location.href = `/package/${statsEl.dataset.packageId}/results`;
                return;
            }

            const tagEl = e.target.closest('.package-tag[data-tag-id]');
            if (!tagEl) return;

            e.preventDefault();
            e.stopPropagation();

            const tagId = parseInt(tagEl.dataset.tagId);
            if (isNaN(tagId)) return;

            state.tagId = tagId;
            state.tagName = tagEl.textContent.trim();
            state.page = 1;
            updateTagButtons();
            fetchAndRenderPackages();
        });
    }

    /**
     * Sets up tag filter button click handlers.
     * Uses event delegation on the popular-tags-section container.
     */
    function setupTagButtons() {
        const section = document.getElementById('popular-tags-section');
        if (!section) return;

        section.addEventListener('click', function (e) {
            const tagBtn = e.target.closest('.tag-filter-btn');
            if (tagBtn) {
                e.preventDefault();
                const tagId = parseInt(tagBtn.dataset.tagId);
                const tagName = tagBtn.dataset.tagName || '';

                if (state.tagId === tagId) {
                    // Deselect
                    state.tagId = null;
                    state.tagName = '';
                } else {
                    state.tagId = tagId;
                    state.tagName = tagName;
                }
                state.page = 1;
                updateTagButtons();
                fetchAndRenderPackages();
                return;
            }

            const clearBtn = e.target.closest('#clear-tag-btn');
            if (clearBtn) {
                e.preventDefault();
                state.tagId = null;
                state.tagName = '';
                state.page = 1;
                updateTagButtons();
                fetchAndRenderPackages();
            }
        });
    }

    /**
     * Updates tag button styles and clear button visibility based on state.
     */
    function updateTagButtons() {
        const section = document.getElementById('popular-tags-section');
        if (!section) return;

        section.querySelectorAll('.tag-filter-btn').forEach(btn => {
            const tagId = parseInt(btn.dataset.tagId);
            if (state.tagId === tagId) {
                btn.classList.remove('tag-default');
                btn.classList.add('tag-active');
            } else {
                btn.classList.remove('tag-active');
                btn.classList.add('tag-default');
            }
        });

        // Show/hide clear button
        let clearBtn = section.querySelector('#clear-tag-btn');
        if (state.tagId) {
            if (!clearBtn) {
                const wrapper = section.querySelector('.d-flex');
                if (wrapper) {
                    const btn = document.createElement('button');
                    btn.type = 'button';
                    btn.className = 'btn btn-sm btn-outline-secondary rounded-pill';
                    btn.id = 'clear-tag-btn';
                    btn.innerHTML = `<svg class="icon me-1" width="16" height="16"><use href="${ICONS_SVG}#i-close"></use></svg> Скинути`;
                    wrapper.appendChild(btn);
                }
            }
        } else {
            clearBtn?.remove();
        }

        updateTagVisibility();
    }

    /**
     * Sets up the tag expand/collapse button click handler.
     */
    function setupTagExpandButton() {
        const section = document.getElementById('popular-tags-section');
        if (!section) return;

        section.addEventListener('click', function (e) {
            const expandBtn = e.target.closest('#tag-expand-btn');
            if (!expandBtn) return;
            e.preventDefault();

            if (visibleTagCount >= totalTags) {
                // Collapse back to first page
                visibleTagCount = TAG_PAGE_SIZE;
            } else {
                // Show next batch
                visibleTagCount = Math.min(visibleTagCount + TAG_PAGE_SIZE, totalTags);
            }
            updateTagVisibility();
        });
    }

    /**
     * Updates tag button visibility based on visibleTagCount.
     * Tags beyond the visible count get the 'tag-hidden' class.
     * The expand button text is updated accordingly.
     * A selected tag is always kept visible regardless of its index.
     */
    function updateTagVisibility() {
        const section = document.getElementById('popular-tags-section');
        if (!section) return;

        const tagBtns = section.querySelectorAll('.tag-filter-btn');
        tagBtns.forEach(btn => {
            const index = parseInt(btn.dataset.tagIndex);
            const isSelected = state.tagId && parseInt(btn.dataset.tagId) === state.tagId;
            if (index >= visibleTagCount && !isSelected) {
                btn.classList.add('tag-hidden');
            } else {
                btn.classList.remove('tag-hidden');
            }
        });

        // Update expand button
        const expandBtn = section.querySelector('#tag-expand-btn');
        if (!expandBtn) return;

        if (totalTags <= TAG_PAGE_SIZE) {
            // Not enough tags to need expand button
            expandBtn.style.display = 'none';
        } else if (visibleTagCount >= totalTags) {
            // All tags visible — show collapse button
            expandBtn.style.display = '';
            expandBtn.textContent = '\u2191 \u0417\u0433\u043e\u0440\u043d\u0443\u0442\u0438';
        } else {
            // More tags to show
            const remaining = totalTags - visibleTagCount;
            expandBtn.style.display = '';
            expandBtn.textContent = `+${remaining} \u0449\u0435`;
        }
    }

    /**
     * Closes all open dropdowns.
     */
    function closeAllDropdowns() {
        document.querySelectorAll('.dropdown-menu.show').forEach(menu => {
            menu.classList.remove('show');
        });
    }

    /**
     * Escapes a text for HTML, inside a quoted attribute too.
     */
    function escapeHtml(text) {
        if (!text) return '';
        const div = document.createElement('div');
        div.textContent = text;
        return div.innerHTML.replace(/"/g, '&quot;');
    }

    // Initialize on DOM ready or immediately if already loaded
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }

    // Re-initialize when page is restored from bfcache (back/forward navigation)
    window.addEventListener('pageshow', function (e) {
        if (e.persisted) {
            // Page was restored from bfcache - reinitialize state from URL
            loadInitialState();
            // Reset any stale dropdown state
            closeAllDropdowns();
        }
    });
})();
