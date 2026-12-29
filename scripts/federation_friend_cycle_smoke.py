#!/usr/bin/env python3
"""Three isolated servers. Remove a friend, cancel, resend and reconnect."""
from concurrent.futures import ThreadPoolExecutor

import federation_metadata_smoke as qa
from federation_standby_smoke import smoke


def cycle(receiver, friends, item, movie):
    owner, sibling = friends
    def api(host, route, body=None, method=None):
        return qa.request(host['base'], '/Plugins/Federation/' + route, host['admin'], body, method=method)
    def connections(host):
        return api(host, 'Configuration')['RemoteServers']
    def send():
        return api(receiver, 'Friends/Send', {'Url': owner['host'], 'ShareAll': False, 'FolderIds': []})['success']

    removed = api(receiver, 'Servers/' + owner['id'], method='DELETE')
    qa.check(removed['success'], 'Remove failed')
    qa.wait_for(lambda: not connections(owner), 'Other owner still has a connection')
    settings = api(receiver, 'Configuration')
    qa.check([r['Id'] for r in settings['RemoteServers']] == [sibling['id']], 'Other friend changed')
    mapping = next(m for m in settings['LibraryMappings'] if m['LocalLibraryName'] == 'QA Federated')
    qa.check([s['ServerId'] for s in mapping['RemoteLibrarySources']] == [sibling['id']], 'Incorrect mapping after removal')
    with ThreadPoolExecutor(max_workers=2) as pool:
        replies = list(pool.map(lambda _: send(), range(2)))
    qa.check(sum(replies) == 1, 'Concurrent sends did not produce one invitation')
    pending = api(receiver, 'Friends')['outgoing']
    qa.check(len(pending) == 1 and len(api(owner, 'Friends')['incoming']) == 1, 'Pending lists disagree')
    cancelled = api(receiver, 'Friends/Outgoing/' + pending[0]['Id'], method='DELETE')
    qa.check(cancelled['success'] and not api(receiver, 'Friends')['outgoing']
             and not api(owner, 'Friends')['incoming'], 'Stale cancelled invitation')
    qa.check(send(), 'Address still blocked after withdrawal')
    invitation = api(owner, 'Friends')['incoming'][0]
    qa.check(invitation['Id'] != pending[0]['Id'], 'Old invite reused')
    qa.check(api(owner, 'Friends/' + invitation['Id'] + '/Accept', {'ShareAll': False, 'FolderIds': []})['success'],
             'Could not accept fresh invitation')
    current = connections(receiver)
    qa.check(len(current) == 2 and len(connections(owner)) == 1 and all(r['Id'] != owner['id'] for r in current),
             'Stale friend or duplicate connection')
    qa.check(not api(receiver, 'Friends')['outgoing'] and not api(owner, 'Friends')['incoming'],
             'A completed invitation remained visible')
    qa.check(not next(s for s in current if s['Id'] != sibling['id']).get('ShareAllLibraries'),
             'Fresh invitation unexpectedly shared libraries')
    def sibling_visible():
        details = qa.request(receiver['base'], f'/Items/{item}?userId={receiver["viewer_id"]}', receiver['viewer'])
        return len(details.get('MediaSources', [])) == 1
    qa.wait_for(sibling_visible, 'Surviving copy did not remain the only version')
    print('FRIENDS PASS remove on both sides, preserve sibling, double send, cancel, resend, fresh approval, one visible copy', flush=True)


if __name__ == '__main__':
    smoke(recovery=cycle, isolated=True)
