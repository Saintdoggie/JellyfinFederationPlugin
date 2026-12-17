#!/usr/bin/env python3
"""Run with the disposable UI lab only. Generated movies; no existing host or media input."""
import os
import shutil

from federation_ui_lab import Lab, qa


BASE = '/Plugins/Federation/MovieRequests'


def field(obj, key):
    return obj.get(key, obj.get(key[0].lower() + key[1:]))


def call(server, route='', body=None, *, admin=False, expected=200):
    return qa.request(server['base'], BASE + route, server['admin' if admin else 'viewer'], body, expected=expected)


def policy_edit(server, sending, receiving):
    friends = field(call(server, '/Admin', admin=True), 'Friends')
    qa.check(len(friends) == 1, 'Expected one mutual direct friend')
    revision = field(friends[0], 'Revision')
    qa.check(isinstance(revision, str) and revision, 'Missing request policy revision')
    return {'ServerId': field(friends[0], 'ServerId'), 'Send': sending, 'Receive': receiving,
            'ExpectedRevision': revision}


def policy(server, sending, receiving):
    call(server, '/Policy', policy_edit(server, sending, receiving), admin=True, expected=204)


def smoke():
    if os.environ.get('FEDERATION_QA_KEEP') == '1':
        raise RuntimeError('This smoke requires disposable lab cleanup')
    lab = Lab()
    lab.names = ['fed-movie-requests-' + role + '-' + lab.suffix for role in ('owner', 'viewer')]
    lab.network = 'fed-movie-requests-' + lab.suffix
    try:
        lab.up()
        owner, viewer = lab.servers
        film = {'Title': 'QA Paper Sky', 'Year': 2026}
        call(viewer, '/Admin', expected=403)
        qa.check(not field(call(viewer, '/Search', film), 'Routes'), 'Routes should start off')
        policy(viewer, True, False)
        qa.check(not field(call(viewer, '/Search', film), 'Routes'), 'No owner consent')
        policy(owner, False, True)
        routes = field(call(viewer, '/Search', film), 'Routes')
        qa.check(len(routes) == 1, 'Owner opt-in not recognized')
        for title in ('QA Here 01', 'QA Friend 01'):
            available = {'Title': title, 'Year': 2026}
            qa.check(field(call(viewer, '/Search', available), 'ItemId'), 'Visible movie missing')
            call(viewer, '/Submit', {'Route': routes[0], 'Film': available}, expected=409)
        ask = {'Route': routes[0], 'Film': film}
        request_id = field(call(viewer, '/Submit', ask), 'Id')
        qa.check(request_id and field(call(viewer, '/Submit', ask), 'Id') == request_id, 'Submit not idempotent')
        qa.check(not call(viewer, admin=True), 'Viewer history exposed to another account')
        inbox = field(call(owner, '/Admin', admin=True), 'Inbox')
        qa.check(len(inbox) == 1 and field(inbox[0], 'State') == 'Pending', 'Unexpected inbox')
        call(owner, '/Decide', {'Id': field(inbox[0], 'Id'), 'Accept': True}, admin=True, expected=204)
        row = call(viewer)[0]
        qa.check(field(row, 'State') == 'Approved' and not field(row, 'Unread') and not field(row, 'ItemId'),
                 'Approval alone produced an availability notice')
        # Publish only a generated test movie into the lab owner’s read-only mount.
        target = lab.work / ('media-' + owner['name']) / 'QA Paper Sky (2026) [imdbid-tt9966001].mkv'
        shutil.copy(lab.work / 'seed.mkv', target)
        qa.request(owner['base'], '/Library/Refresh', owner['admin'], {}, expected=204)
        qa.wait_for(lambda: any(m['Name'] == film['Title'] for m in lab.movies(owner['base'], owner['admin'])),
                    'The owner did not scan the fixture')

        def ready():
            qa.request(viewer['base'], '/Plugins/Federation/Refresh', viewer['admin'], {})
            rows = call(viewer)
            if not rows:
                return False
            notice = rows[0]
            return field(notice, 'State') == 'Available' and field(notice, 'ItemId') and field(notice, 'Unread')

        qa.wait_for(ready, 'Authorized copy not reported', 240)
        qa.run(['podman', 'restart', viewer['name']])
        viewer['base'] = 'http://' + qa.run(['podman', 'port', viewer['name'], '8096/tcp'])
        qa.wait_for(ready, 'Unread notice did not survive restart', 240)
        call(viewer, '/' + request_id + '/Seen', {}, expected=204)
        qa.check(not call(viewer), 'Dismissal not retained')
        stale = policy_edit(owner, True, True)
        policy(owner, False, False)
        call(owner, '/Policy', stale, admin=True, expected=409)
        policy(owner, False, True)
        call(owner, '/Policy', stale, admin=True, expected=409)
        policy(owner, False, False)
        qa.check(not field(call(viewer, '/Search', {'Title': 'QA Next', 'Year': 2026}), 'Routes'), 'Stale route')
        print('MOVIE REQUESTS PASS: opt-in, visibility, deduplication, approval, private availability and restart')
    finally:
        lab.down()
        shutil.rmtree(lab.work, ignore_errors=True)


if __name__ == '__main__':
    smoke()
