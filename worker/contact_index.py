"""Ephemeral index of contact display metadata, never message bodies or an on-disk export."""
import worker_log


class ContactIndex:
    def __init__(self, rows):
        self.entries = []
        self.postings = {}
        skipped = 0
        unindexed = 0
        for row in rows:
            try:
                username, nick, remark, alias, avatar, modified = row
            except (TypeError, ValueError) as error:
                # A schema variant can project fewer columns; one malformed row
                # must not cost the user the whole contact list.
                skipped += 1
                if skipped == 1:
                    worker_log.exception("contact-index row columns=%s" % (
                        len(row) if hasattr(row, '__len__') else '?'), error)
                continue
            if not isinstance(username, str) or not username:
                continue
            fields = tuple(_text(value).casefold() for value in (username, nick, remark, alias))
            entry = {'id': username,
                     'name': _text(remark or nick or alias or username).strip() or username,
                     'wechat': _text(alias or username).strip() or username}
            if isinstance(avatar, str) and len(avatar) <= 4096 and avatar.startswith(('https://', 'http://')):
                entry['avatarUrl'] = avatar
            timestamp = modified if isinstance(modified, (int, float)) else 0
            index = len(self.entries)
            self.entries.append((entry, fields, timestamp))
            try:
                grams = set()
                for field in fields:
                    grams.update(field)
                    grams.update(field[i:i+2] for i in range(len(field)-1))
                for gram in grams:
                    self.postings.setdefault(gram, set()).add(index)
            except TypeError as error:
                # Same rule as the skipped rows above: one row that cannot be
                # indexed must not cost the whole list. The entry stays
                # reachable by the empty search; a keyword search may miss
                # it. Only the row ordinal and field types are logged.
                unindexed += 1
                if unindexed == 1:
                    worker_log.exception(
                        "contact-index grams row=%d fields=%s" % (
                            index, ",".join(type(field).__name__ for field in fields)), error)
                continue
        if skipped:
            worker_log.line("contact-index skipped-rows=%d rows=%d" % (skipped, len(rows)))
        if unindexed:
            worker_log.line("contact-index unindexed-rows=%d rows=%d" % (unindexed, len(rows)))

    def search(self, query, limit=60):
        query = (query or '').strip().casefold()
        if not query:
            candidates = range(len(self.entries))
        else:
            grams = {query} if len(query) == 1 else {query[i:i+2] for i in range(len(query)-1)}
            lists = sorted((self.postings.get(gram, set()) for gram in grams), key=len)
            candidates = lists[0].copy()
            for matches in lists[1:]:
                candidates.intersection_update(matches)
        found = []
        for index in candidates:
            entry, fields, modified = self.entries[index]
            if query and not any(query in field for field in fields):
                continue
            rank = 0 if query in fields else 1 if any(field.startswith(query) for field in fields) else 2
            found.append((rank, -modified, entry['name'].casefold(), entry['id'], entry))
        found.sort(key=lambda item: item[:4])
        return [item[4] for item in found[:limit]]


def _text(value):
    """One display value as searchable text: never a dict, never None."""
    if isinstance(value, str):
        return value
    if value is None:
        return ''
    if isinstance(value, bytes):
        return value.decode('utf-8', 'ignore')
    if isinstance(value, (int, float)):
        return str(value)
    # A structured value has no name to search; its type names it without content.
    return worker_log.type_name(value)
