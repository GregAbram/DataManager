/* DMStates.js
 *
 * DataManager states in the compose UI (SPEC.md 14.3 in the DataManager
 * repository). With a DataManager configured, abr_server edits the ABR part
 * of the DataManager's current state: Save As names it (nothing reaches apps
 * until then), and the state list opens or deletes saved states.
 *
 * Copyright (C) 2026, University of Texas at Austin
 * Authors: Greg Abram <gda@tacc.utexas.edu>
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

// Latest status: {enabled, connected, current, states, data, warning}.
export let dmStatus = { enabled: false };
let lastWarning = '';

export async function refreshDMStatus() {
    try {
        dmStatus = await fetch('/api/dm/states').then((r) => r.json());
    } catch (e) {
        dmStatus = { enabled: false };
    }
    showStatus();
    return dmStatus;
}

async function post(what, name) {
    let resp = await fetch('/api/dm/' + what, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ name: name }),
    });
    let result = await resp.json();
    if (result.status) dmStatus = result.status;
    showStatus();
    if (!result.ok) alert(result.error);
    return result.ok;
}

export const dmSaveAs = (name) => post('save-as', name);
export const dmOpen = (name) => post('open', name);
export const dmDelete = (name) => post('delete', name);

// The state name in the header, and a warning for time ranges that don't overlap.
function showStatus() {
    if (!dmStatus.enabled) return;
    let text = !dmStatus.connected ? 'DataManager not reachable'
        : dmStatus.current ? dmStatus.current
        : 'Not shared yet: Save As to name this state';
    $('#state-header #state-name').text(text).attr('title', dmStatus.current
        ? 'DataManager state. Edits go live to every app following it.'
        : 'Apps see nothing until the state has a name.');
    if (dmStatus.warning && dmStatus.warning != lastWarning && $.toast) {
        $.toast({ heading: 'Time ranges', text: dmStatus.warning, icon: 'warning', hideAfter: 10000 });
    }
    lastWarning = dmStatus.warning || '';
}

export function dmSaveAsDialog() {
    let $dialog = $('<div>', { title: 'Save state as (DataManager)', id: 'save-as-dialog' }).dialog({
        resizable: false,
        height: 'auto',
        width: 400,
        modal: true,
        buttons: {
            "Save": function () {
                let name = $(this).find('input').val().trim();
                if (name) dmSaveAs(name).then((ok) => { if (ok) $(this).dialog('destroy'); });
            },
            "Cancel": function () { $(this).dialog('destroy'); },
        },
    });
    let names = dmStatus.states || [];
    $dialog.append($('<p>', { text: 'Every ABR app following the DataManager\'s current state shows it. ' +
                                    'Later edits are saved to it as you make them.' }));
    $dialog.append($('<input>', { type: 'text', val: dmStatus.current || '' }).on('input', (evt) => {
        $('.save-as-warning').remove();
        let name = $(evt.target).val().trim();
        if (names.includes(name)) {
            $(evt.target).after($('<p>', { class: 'save-as-warning', text: `State '${name}' exists and will be replaced` }));
        }
    }).on('keyup', (evt) => {
        if (evt.key == 'Enter') $dialog.parent().find('.ui-button').filter((_i, el) => $(el).text() == 'Save').trigger('click');
    }));
}

export async function dmStatesDialog() {
    await refreshDMStatus();
    let $dialog = $('<div>', { title: 'DataManager states', id: 'load-state-dialog' }).dialog({
        resizable: false,
        height: 'auto',
        width: Math.min($('body').width() * 0.75, 700),
        modal: true,
        position: { my: 'center top', at: 'center top', of: window },
        buttons: { "Close": function () { $(this).dialog('destroy'); } },
    });
    if (!dmStatus.connected) {
        $dialog.append($('<p>', { text: 'The DataManager is not reachable.' }));
        return;
    }
    if (!(dmStatus.states || []).length) {
        $dialog.append($('<p>', { text: 'No states yet. Save As names one.' }));
        return;
    }
    let $list = $('<div>', { class: 'state-list' });
    for (const name of dmStatus.states) {
        let current = name == dmStatus.current;
        $list.append($('<div>', { class: 'state-selector rounded' + (current ? ' selected-state' : '') })
            .append($('<p>', { class: 'state-name', text: name + (current ? ' (current)' : '') }))
            .append($('<div>', { class: 'state-hover-controls' })
                .append($('<button>', { text: 'Open', disabled: current }).on('click', () => {
                    dmOpen(name).then((ok) => { if (ok) $dialog.dialog('destroy'); });
                }))
                .append($('<button>', { text: 'Delete', disabled: current,
                                        title: current ? 'The current state cannot be deleted' : '',
                                        css: { 'background-color': '#ffdddd' } }).on('click', (evt) => {
                    if (confirm(`Delete state '${name}' from the DataManager?`)) {
                        dmDelete(name).then((ok) => { if (ok) $(evt.target).closest('.state-selector').remove(); });
                    }
                }))));
    }
    $dialog.append($list);
}
