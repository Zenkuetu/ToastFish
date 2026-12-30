#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""ToastFish Dashboard Generator

读取 inami.db，生成单文件 CyberAnime Vue 3 学习驾驶舱。
输出：../ToastFish/Resources/dashboard.html（不写数据库）。
"""

import sqlite3
import json
import os
import re
import sys
import socket
import subprocess
from datetime import datetime, timedelta, date as _date
from collections import defaultdict

_SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if os.path.basename(_SCRIPT_DIR) == 'Resources':
    _RES_DIR = _SCRIPT_DIR
else:
    _RES_DIR = os.path.join(_SCRIPT_DIR, '..', 'ToastFish', 'Resources')
DB_PATH = os.path.join(_RES_DIR, 'inami.db')
OUTPUT_PATH = os.path.join(_RES_DIR, 'dashboard.html')

EXCLUDE_TABLES = {'Count', 'Global', 'StudyLog', 'Goin', 'StdJp_Mid', 'sqlite_sequence'}
SM2_REQUIRED_COLUMNS = {'headWord', 'difficulty', 'daysBetweenReviews', 'lastScore', 'status'}

BOOK_NAMES = {
    'CET4_1': '四级核心词汇', 'CET4_3': '四级完整词汇',
    'CET6_1': '六级核心词汇', 'CET6_2': '六级新增词汇', 'CET6_3': '六级完整词汇',
    'Level4_1': '专四真题高频词', 'Level4luan_2': '专四核心词汇',
    'Level8_1': '专八真题高频词', 'Level8luan_2': '专八核心词汇',
    'KaoYan_1': '考研必考词汇', 'KaoYan_2': '考研完整词汇', 'KaoYan_3': '考研词频词汇',
    'GMAT_3': 'GMAT 词汇', 'GRE_2': 'GRE 词汇', 'IELTS_3': 'IELTS 词汇',
    'TOEFL_2': 'TOEFL 词汇', 'SAT_2': 'SAT 词汇',
    'Goin': '顺序五十音', 'StdJp_Mid': '标准日本语中级词汇',
}


def get_db():
    conn = sqlite3.connect(DB_PATH)
    conn.row_factory = sqlite3.Row
    return conn


def _parse_ymd(s):
    """解析 yyyy/M/d 或 yyyy-MM-dd 日期前缀；失败返回 None。"""
    m = re.match(r'(\d{4})[/-](\d{1,2})[/-](\d{1,2})', str(s or ''))
    if not m:
        return None
    try:
        return _date(int(m.group(1)), int(m.group(2)), int(m.group(3)))
    except ValueError:
        return None


def read_all_data(conn):
    studylog = [dict(r) for r in conn.execute('SELECT * FROM StudyLog ORDER BY date').fetchall()]
    for r in studylog:
        r['scoreUnknown'] = any((r[k] or 0) < 0 for k in
                                ('scoreEASY', 'scoreGOOD', 'scoreHARD', 'scoreAGAIN'))
        if r['scoreUnknown']:
            r['scoreEASY'] = r['scoreGOOD'] = r['scoreHARD'] = r['scoreAGAIN'] = 0

    global_row = conn.execute('SELECT * FROM Global').fetchone()
    global_config = dict(global_row) if global_row else {}
    counts = {r['bookName']: {'number': r['number'], 'current': r['current']}
              for r in conn.execute('SELECT * FROM Count').fetchall()}

    all_books = [r[0] for r in conn.execute(
        "SELECT name FROM sqlite_master WHERE type='table'").fetchall()]
    book_stats = {}
    for t in all_books:
        if t in EXCLUDE_TABLES or t.startswith('_'):
            continue
        try:
            total = conn.execute(f'SELECT COUNT(*) FROM [{t}]').fetchone()[0]
            learned = conn.execute(f'SELECT COUNT(*) FROM [{t}] WHERE status != 0').fetchone()[0]
            mastered = conn.execute(f'SELECT COUNT(*) FROM [{t}] WHERE status = 5').fetchone()[0]
            if total > 0:
                book_stats[t] = {'total': total, 'learned': learned, 'mastered': mastered}
        except Exception:
            pass

    current_book = global_config.get('currentBookName', 'CET6_3')
    words = []
    try:
        cols = {r[1] for r in conn.execute(f'PRAGMA table_info([{current_book}])')}
        due_expr = 'dateLearingDue' if 'dateLearingDue' in cols else 'NULL AS dateLearingDue'
        words = [dict(r) for r in conn.execute(
            f'SELECT wordRank, headWord, pos, tranCN, difficulty, daysBetweenReviews, '
            f'lastScore, status, dateLastReviewed, {due_expr} '
            f'FROM [{current_book}] WHERE status != 0').fetchall()]
    except Exception:
        pass

    all_words = read_all_learned_words(conn, all_books, current_book)
    return studylog, global_config, counts, words, all_words, book_stats, current_book


def read_all_learned_words(conn, tables, current_book=None):
    """汇总全部词库的已学词，按 headWord 去重。

    #157：当前词书优先，避免同一单词在旧词书里的历史行覆盖正在使用的记忆状态；
    其余重复项取最近学习记录，而不是简单比较 status/difficulty。
    """
    best = {}
    for t in tables:
        if t in EXCLUDE_TABLES or t.startswith('_'):
            continue
        try:
            cols = {r[1] for r in conn.execute(f'PRAGMA table_info([{t}])')}
            if not SM2_REQUIRED_COLUMNS <= cols:
                continue
            rank_expr = 'wordRank' if 'wordRank' in cols else '0 AS wordRank'
            pos_expr = 'pos' if 'pos' in cols else "'' AS pos"
            tran_expr = 'tranCN' if 'tranCN' in cols else "'' AS tranCN"
            dlr_expr = 'dateLastReviewed' if 'dateLastReviewed' in cols else 'NULL AS dateLastReviewed'
            due_expr = 'dateLearingDue' if 'dateLearingDue' in cols else 'NULL AS dateLearingDue'
            rows = conn.execute(
                f'SELECT {rank_expr}, headWord, {pos_expr}, {tran_expr}, difficulty, '
                f'daysBetweenReviews, lastScore, status, {dlr_expr}, {due_expr} '
                f'FROM [{t}] WHERE status != 0').fetchall()
        except Exception:
            continue
        for r in rows:
            w = dict(r)
            w['book'] = t
            key = (w.get('headWord') or '').strip()
            if not key:
                continue
            w['headWord'] = key
            cur = best.get(key)
            if cur is None or _word_row_priority(w, current_book) > _word_row_priority(cur, current_book):
                best[key] = w
    return list(best.values())


def _word_row_priority(w, current_book):
    dlr = _parse_ymd(w.get('dateLastReviewed'))
    due = _parse_ymd(w.get('dateLearingDue'))
    stamp = dlr or due or _date.min
    return (
        1 if w.get('book') == current_book else 0,
        stamp.toordinal(),
        1 if int(w.get('status') or 0) == 5 else 0,
        float(w.get('daysBetweenReviews') or 0),
    )


def read_essay_logs(conn):
    try:
        conn.row_factory = sqlite3.Row
        rows = conn.execute('SELECT * FROM EssayLog ORDER BY createdAt DESC').fetchall()
        logs = []
        for r in rows:
            log = dict(r)
            try:
                log['words'] = json.loads(log['words'])
            except Exception:
                pass
            try:
                log['questions'] = json.loads(log['questions'])
            except Exception:
                pass
            try:
                raw = log.get('answers')
                log['answers'] = json.loads(raw) if raw else []
            except Exception:
                log['answers'] = []
            logs.append(log)
        conn.row_factory = None
        return logs
    except Exception:
        conn.row_factory = None
        return []


# 用于错词归因的轻量词形还原；只把答案归因到该篇短文的目标词。
_IRREGULAR = {
    'went': 'go', 'gone': 'go', 'did': 'do', 'done': 'do', 'made': 'make',
    'had': 'have', 'has': 'have', 'was': 'be', 'were': 'be', 'been': 'be',
    'said': 'say', 'saw': 'see', 'seen': 'see', 'took': 'take', 'taken': 'take',
    'gave': 'give', 'given': 'give', 'got': 'get', 'gotten': 'get',
    'wrote': 'write', 'written': 'write', 'knew': 'know', 'known': 'know',
    'thought': 'think', 'brought': 'bring', 'bought': 'buy', 'taught': 'teach',
    'caught': 'catch', 'found': 'find', 'held': 'hold', 'left': 'leave',
    'felt': 'feel', 'kept': 'keep', 'meant': 'mean', 'met': 'meet',
    'paid': 'pay', 'ran': 'run', 'sold': 'sell', 'sent': 'send',
    'spent': 'spend', 'stood': 'stand', 'told': 'tell', 'understood': 'understand',
    'won': 'win', 'lost': 'lose',
}


def _word_stems(form):
    s = (form or '').strip().lower().replace('’', "'")
    s = re.sub(r'^[^a-z]+|[^a-z]+$', '', s)
    if not s:
        return set()
    out = {s}
    if s in _IRREGULAR:
        out.add(_IRREGULAR[s])
    if s.endswith('ies') and len(s) > 3:
        out.add(s[:-3] + 'y')
    if s.endswith('ied') and len(s) > 3:
        out.add(s[:-3] + 'y')
    if s.endswith('es') and len(s) > 2:
        out.update((s[:-2], s[:-1]))
    elif s.endswith('s') and len(s) > 1:
        out.add(s[:-1])
    if s.endswith('ed') and len(s) > 2:
        base = s[:-2]
        out.update((base, s[:-1], base + 'e'))
        if len(base) > 2 and base[-1] == base[-2]:
            out.add(base[:-1])
    if s.endswith('ing') and len(s) > 3:
        base = s[:-3]
        out.update((base, base + 'e'))
        if len(base) > 2 and base[-1] == base[-2]:
            out.add(base[:-1])
    return out


def _word_form_match(head, answer):
    return bool(_word_stems(head) & _word_stems(answer))


def compute_wrong_words(essay_logs, conn):
    """错词本：只统计短文本轮目标词，避免把普通挖空误记成用户错词。"""
    agg = {}
    total_wrong = 0
    skipped = 0
    for log in essay_logs or []:
        book = log.get('bookName') or ''
        created = log.get('createdAt') or ''
        raw_targets = log.get('words')
        targets = [str(x).strip() for x in raw_targets if str(x).strip()] \
            if isinstance(raw_targets, list) else []
        for a in (log.get('answers') or []):
            if not isinstance(a, dict) or a.get('ok'):
                continue
            ans = a.get('ans')
            if not isinstance(ans, str) or not ans.strip():
                continue
            ans = ans.strip()
            target = next((t for t in targets if _word_form_match(t, ans)), None)
            if target is None:
                skipped += 1
                continue
            total_wrong += 1
            key = (book, target.lower())
            e = agg.get(key)
            if e is None:
                e = {'word': target, 'book': book,
                     'bookName': BOOK_NAMES.get(book, book),
                     'times': 0, 'lastAt': ''}
                agg[key] = e
            e['times'] += 1
            if created > e['lastAt']:
                e['lastAt'] = created

    info = {}
    try:
        tables = set(r[0] for r in conn.execute(
            "SELECT name FROM sqlite_master WHERE type='table'").fetchall())
        by_book = {}
        for e in agg.values():
            by_book.setdefault(e['book'], set()).add(e['word'])
        for book, words in by_book.items():
            if book not in tables:
                continue
            wl = list(words)
            for i in range(0, len(wl), 400):
                chunk = wl[i:i + 400]
                ph = ','.join('?' * len(chunk))
                sql = ('SELECT headWord, tranCN, status, lastScore, daysBetweenReviews '
                       'FROM [%s] WHERE headWord COLLATE NOCASE IN (%s)' % (book, ph))
                for row in conn.execute(sql, chunk).fetchall():
                    info[(book, (row[0] or '').strip().lower())] = row
    except Exception:
        info = {}

    out = []
    for e in agg.values():
        row = info.get((e['book'], e['word'].strip().lower()))
        e['inBook'] = row is not None
        e['status'] = int(row[2] or 0) if row is not None else 0
        e['lastScore'] = round(row[3] or 0, 2) if row is not None else 0
        e['days'] = round(row[4] or 0, 1) if row is not None else 0
        e['tranCN'] = (row[1] or '') if row is not None else ''
        e['state'] = ('missing' if row is None else
                      'new' if e['status'] == 0 else
                      'learning' if e['status'] != 5 else 'known')
        out.append(e)
    out.sort(key=lambda x: x['lastAt'], reverse=True)
    out.sort(key=lambda x: -x['times'])
    return {'words': out, 'total': total_wrong, 'distinct': len(out), 'skipped': skipped}


# 薄弱词只描述「已进入 Reviewed 且有真实评分」的词。Good=0.8 是通过，
# 不再把默认 difficulty=0.3 / interval=3 或仍在学习阶段的词一概算作顽固词。
STUBBORN_FAIL = 0.8
STUBBORN_HARD = 0.45


def _is_rated_reviewed(w):
    score = w.get('lastScore')
    return int(w.get('status') or 0) == 5 and score is not None and score > 0


def is_stubborn(w):
    if not _is_rated_reviewed(w):
        return False
    return w['lastScore'] < STUBBORN_FAIL or (w.get('difficulty') or 0) >= STUBBORN_HARD


def _due_date(w, today):
    """学习/重学看 dateLearingDue；Reviewed 看上次复习 + 当前间隔。"""
    if int(w.get('status') or 0) != 5:
        return _parse_ymd(w.get('dateLearingDue')) or today
    dlr = _parse_ymd(w.get('dateLastReviewed'))
    interval = float(w.get('daysBetweenReviews') or 0)
    if not dlr or interval <= 0:
        return None
    return dlr + timedelta(days=max(1, int(round(interval))))


def _score_totals(rows):
    return tuple(sum(r[k] for r in rows) for k in
                 ('scoreEASY', 'scoreGOOD', 'scoreHARD', 'scoreAGAIN'))


def compute_page1(studylog, all_words, counts, book_stats, current_book, current_words=None):
    """概览驾驶舱：默认聚焦当前词书，历史词书只在进度区展示。"""
    today = datetime.now().date()
    current_words = current_words if current_words is not None else [
        w for w in all_words if w.get('book') == current_book]
    total_reviewed = sum(r['wordsReviewed'] for r in studylog)
    scored_rows = [r for r in studylog if not r['scoreUnknown']]
    total_easy, total_good, total_hard, total_again = _score_totals(scored_rows)

    dates = sorted(set(r['date'] for r in studylog))
    max_streak = tail_streak = 0
    prev = None
    for ds in dates:
        d = _parse_ymd(ds)
        if d is None:
            continue
        tail_streak = tail_streak + 1 if prev is not None and (d - prev).days == 1 else 1
        max_streak = max(max_streak, tail_streak)
        prev = d
    current_streak = tail_streak if prev and (today - prev).days <= 1 else 0

    cur_stats = book_stats.get(current_book, {})
    book_total = cur_stats.get('total') or counts.get(current_book, {}).get('number', 0)
    book_current = cur_stats.get('learned') or counts.get(current_book, {}).get('current', 0)

    rated = [w for w in current_words if _is_rated_reviewed(w)]
    passed = [w for w in rated if w['lastScore'] >= 0.8]
    weak = [w for w in current_words if is_stubborn(w)]
    stable = [w for w in rated if w['lastScore'] >= 0.8 and not is_stubborn(w)]
    retention = round(len(passed) / len(rated) * 100, 1) if rated else 0.0
    learning_count = sum(1 for w in current_words if int(w.get('status') or 0) != 5)
    new_steps = sum(1 for w in current_words if int(w.get('status') or 0) in (1, 2))
    relearn_steps = sum(1 for w in current_words if int(w.get('status') or 0) in (3, 4))
    unrated_reviewed = sum(1 for w in current_words
                           if int(w.get('status') or 0) == 5 and not _is_rated_reviewed(w))

    overdue = due_today = learning_due = unscheduled = 0
    forecast_counts = [0] * 14
    for w in current_words:
        due = _due_date(w, today)
        if due is None:
            unscheduled += 1
            continue
        late = (today - due).days
        if late > 0:
            overdue += 1
        elif late == 0:
            due_today += 1
        if late >= 0 and int(w.get('status') or 0) != 5:
            learning_due += 1
        if 0 <= late < 14:
            forecast_counts[late] += 1
    due_focus = overdue + due_today
    review_forecast = [{'label': '已逾期', 'count': overdue, 'kind': 'overdue'},
                       {'label': '今天', 'count': forecast_counts[0], 'kind': 'today'}]
    for i in range(1, 14):
        d = today + timedelta(days=i)
        review_forecast.append({'label': d.strftime('%m-%d'), 'count': forecast_counts[i],
                                'kind': 'future'})

    active30 = sum(1 for r in studylog
                   if _parse_ymd(r['date']) and 0 <= (today - _parse_ymd(r['date'])).days < 30)
    recent14 = [r for r in studylog
                if _parse_ymd(r['date']) and 0 <= (today - _parse_ymd(r['date'])).days < 14]
    previous14 = [r for r in studylog
                  if _parse_ymd(r['date']) and 14 <= (today - _parse_ymd(r['date'])).days < 28]
    total14 = sum(r['wordsReviewed'] for r in recent14)
    prev14 = sum(r['wordsReviewed'] for r in previous14)
    avg14 = total14 / 14.0
    prev_avg14 = prev14 / 14.0
    trend14 = ((avg14 - prev_avg14) / prev_avg14 * 100) if prev_avg14 > 0 else None
    recent30_rows = [r for r in scored_rows
                     if _parse_ymd(r['date']) and 0 <= (today - _parse_ymd(r['date'])).days < 30]
    e30, g30, h30, a30 = _score_totals(recent30_rows)
    scored30 = e30 + g30 + h30 + a30
    recent_accuracy = round((e30 + g30) / scored30 * 100, 1) if scored30 else 0.0

    trend_text = '暂无对照' if trend14 is None else f'{trend14:+.0f}% 较前14天'
    stable_pct = round(len(stable) / book_total * 100, 1) if book_total else 0.0
    kpis = [
        {'icon': '◷', 'value': due_focus, 'label': '今日待复习', 'format': 'int', 'tone': 'amber',
         'sub': f'逾期 {overdue} · 今日到期 {due_today} · 学习/重学 {learning_due}'},
        {'icon': '↻', 'value': learning_count, 'label': '学习 / 重学中', 'format': 'int', 'tone': 'cyan',
         'sub': f'新学阶段 {new_steps} · 重学阶段 {relearn_steps} · 待首评 {unrated_reviewed}'},
        {'icon': '◇', 'value': len(weak), 'label': '薄弱词', 'format': 'int', 'tone': 'magenta',
         'sub': f'占当前已学 {(len(weak) / len(current_words) * 100 if current_words else 0):.1f}% · 失败或高难度'},
        {'icon': '▦', 'value': round(active30 / 30 * 100, 1), 'label': '近30天坚持度', 'format': 'pct', 'tone': 'green',
         'sub': f'{active30} / 30 天有学习 · 当前连续 {current_streak} 天'},
        {'icon': 'ϟ', 'value': round(avg14, 1), 'label': '近14天日均词次', 'format': 'dec', 'tone': 'cyan',
         'sub': f'共 {total14} 词次 · {trend_text}'},
        {'icon': '▰', 'value': stable_pct, 'label': '稳定掌握进度', 'format': 'pct', 'tone': 'magenta',
         'sub': f'{len(stable)} / {book_total} 词 · 已接触 {book_current}'},
    ]

    stages = [
        {'key': 'stable', 'label': '稳定掌握', 'count': len(stable),
         'pct': round(len(stable) / book_total * 100, 1) if book_total else 0},
        {'key': 'weak', 'label': '薄弱词', 'count': len(weak),
         'pct': round(len(weak) / book_total * 100, 1) if book_total else 0},
        {'key': 'learning', 'label': '学习 / 待巩固', 'count': len(current_words) - len(stable) - len(weak),
         'pct': round((len(current_words) - len(stable) - len(weak)) / book_total * 100, 1) if book_total else 0},
        {'key': 'new', 'label': '未学', 'count': max(0, book_total - len(current_words)),
         'pct': round(max(0, book_total - len(current_words)) / book_total * 100, 1) if book_total else 0},
    ]

    if not current_words:
        coach = {'title': '先开始第一轮学习', 'tone': 'cyan',
                 'text': '当前词书还没有学习记录。完成一轮后，这里会按到期压力和真实回忆表现给出建议。'}
    elif overdue > 0:
        coach = {'title': '先清逾期，再推进新词', 'tone': 'amber',
                 'text': f'当前词书有 {overdue} 个词已逾期、{due_today} 个今日到期。先处理复习队列；另有 {len(weak)} 个薄弱词需要优先回忆。'}
    elif rated and retention < 80:
        coach = {'title': '先修复记忆保持率', 'tone': 'magenta',
                 'text': f'当前成熟词保持率 {retention:.1f}%，建议减少新词，优先重学 {len(weak)} 个薄弱词。'}
    elif recent_accuracy >= 95:
        coach = {'title': '回忆偏轻松，可增加提取强度', 'tone': 'green',
                 'text': f'近30天作答通过率 {recent_accuracy:.1f}%。可以保持间隔扩张，适当增加新词或先回忆再看释义。'}
    else:
        coach = {'title': '保持当前节奏', 'tone': 'cyan',
                 'text': f'近30天作答通过率 {recent_accuracy:.1f}%，今日待复习 {due_focus} 词。完成到期队列后再推进新词即可。'}

    by_date = {r['date']: r for r in studylog}
    daily_trend = []
    cumulative = []
    acc = 0
    if dates:
        d = _parse_ymd(dates[0])
        last = _parse_ymd(dates[-1])
        while d <= last:
            ds = d.strftime('%Y-%m-%d')
            r = by_date.get(ds)
            w = r['wordsReviewed'] if r else 0
            e = r['scoreEASY'] if r else 0
            g = r['scoreGOOD'] if r else 0
            h = r['scoreHARD'] if r else 0
            a = r['scoreAGAIN'] if r else 0
            scored = e + g + h + a
            acc += w
            daily_trend.append({
                'date': ds, 'words': w, 'easy': e, 'good': g, 'hard': h, 'again': a,
                'accuracy': round((e + g) / scored * 100, 1) if scored and not (r and r['scoreUnknown']) else None,
                'quality': round((e + g * 0.8 + h * 0.7 + a * 0.5) / scored * 100, 1) if scored and not (r and r['scoreUnknown']) else None,
                'scoreUnknown': bool(r and r['scoreUnknown']),
            })
            cumulative.append({'date': ds, 'cumulative': acc})
            d += timedelta(days=1)
    for i, row in enumerate(daily_trend):
        day = _parse_ymd(row['date'])
        window = [x for x in daily_trend[max(0, i - 6):i + 1]
                  if 0 <= (day - _parse_ymd(x['date'])).days <= 6 and not x['scoreUnknown']]
        se = sum(x['easy'] for x in window)
        sg = sum(x['good'] for x in window)
        sh = sum(x['hard'] for x in window)
        sa = sum(x['again'] for x in window)
        ss = se + sg + sh + sa
        row['accuracy7'] = round((se + sg) / ss * 100, 1) if ss else None
        row['quality7'] = round((se + sg * 0.8 + sh * 0.7 + sa * 0.5) / ss * 100, 1) if ss else None

    end_sunday = today + timedelta(days=(6 - today.weekday()))
    start_date = end_sunday - timedelta(days=20 * 7 - 1)
    date_word_map = {r['date']: r['wordsReviewed'] for r in studylog}
    estimated_days = set(r['date'] for r in studylog if r['scoreUnknown'])
    calendar_data = []
    d = start_date
    while d <= end_sunday:
        ds = d.strftime('%Y-%m-%d')
        calendar_data.append({'date': ds, 'count': date_word_map.get(ds, 0),
                              'estimated': ds in estimated_days, 'weekday': d.weekday(),
                              'week': (d - start_date).days // 7, 'future': d > today})
        d += timedelta(days=1)

    diff_hist = []
    for i in range(10):
        lo = round(i * 0.1, 1)
        hi = round(lo + 0.1, 1)
        cnt = sum(1 for w in current_words if w['difficulty'] >= lo) if i == 9 else sum(
            1 for w in current_words if lo <= w['difficulty'] < hi)
        diff_hist.append({'label': f'{lo:.1f}-{hi:.1f}', 'count': cnt,
                          'desirable': lo < 0.35 and hi > 0.15})

    interval_buckets = [('<1天', 0, 1), ('1-3天', 1, 3), ('3-7天', 3, 7),
                        ('1-2周', 7, 14), ('2-4周', 14, 30), ('1-2月', 30, 60), ('>2月', 60, 9999)]
    interval_hist = []
    for label, lo, hi in interval_buckets:
        cnt = sum(1 for w in rated if lo <= w['daysBetweenReviews'] < hi)
        interval_hist.append({'label': label, 'count': cnt})

    book_progress = []
    for name, stats in sorted(book_stats.items(), key=lambda x: x[1]['learned'], reverse=True):
        if stats['total'] > 0:
            book_progress.append({'name': name, 'display': BOOK_NAMES.get(name, name),
                                  'total': stats['total'], 'learned': stats['learned'],
                                  'mastered': stats['mastered'],
                                  'pct': round(stats['learned'] / stats['total'] * 100, 1)})

    return {
        'kpis': kpis,
        'hero': {'value': retention, 'label': '记忆保持率',
                 'maturePassed': len(passed), 'matureRated': len(rated),
                 'recentAccuracy': recent_accuracy, 'learned': len(current_words),
                 'streak': current_streak, 'active30': active30},
        'heroStreaks': [{'label': '当前连续天数', 'value': current_streak},
                        {'label': '最长连续天数', 'value': max_streak}],
        'stages': stages, 'coach': coach,
        'currentBook': current_book, 'currentBookDisplay': BOOK_NAMES.get(current_book, current_book),
        'dailyTrend': daily_trend, 'cumulative': cumulative,
        'reviewForecast': review_forecast, 'calendarData': calendar_data,
        'diffHist': diff_hist, 'intervalHist': interval_hist, 'bookProgress': book_progress,
        'totalReviewed': total_reviewed, 'totalWords': len(current_words),
        'totalWordsAll': len(all_words),
        'startedBooks': sum(1 for b in book_progress if b['learned'] > 0),
        'totalBooks': len(book_progress),
        'totalEasy': total_easy, 'totalGood': total_good, 'totalHard': total_hard, 'totalAgain': total_again,
    }


def compute_page2(studylog, words):
    """记忆诊断：只展示数据库能支持的观察，不拟合遗忘曲线或半衰期。"""
    if not words:
        return _empty_page2()
    rated = [w for w in words if _is_rated_reviewed(w)]

    forgetting_buckets = [('<1天', 0, 1), ('1-3天', 1, 3), ('3-7天', 3, 7),
                          ('1-2周', 7, 14), ('2-4周', 14, 30), ('1-2月', 30, 60), ('>2月', 60, float('inf'))]
    forgetting_data = []
    for label, lo, hi in forgetting_buckets:
        bucket = [w for w in rated if lo <= w['daysBetweenReviews'] < hi]
        n = len(bucket)
        again = sum(1 for w in bucket if w['lastScore'] <= 0.5)
        hard = sum(1 for w in bucket if 0.5 < w['lastScore'] < 0.8)
        good = sum(1 for w in bucket if w['lastScore'] == 0.8)
        easy = sum(1 for w in bucket if w['lastScore'] > 0.8)
        forgetting_data.append({'label': label, 'count': n, 'again': again, 'hard': hard,
                                'good': good, 'easy': easy,
                                'passRate': round((good + easy) / n * 100, 1) if n else None})

    stability_points = [{'word': w['headWord'], 'interval': round(w['daysBetweenReviews'], 1),
                         'score': round(w['lastScore'], 2), 'status': w['status'],
                         'difficulty': round(w['difficulty'], 4)} for w in rated]

    diff_buckets_detailed = []
    for i in range(10):
        lo = round(i * 0.1, 1)
        hi = round((i + 1) * 0.1, 1)
        cnt = sum(1 for w in words if w['difficulty'] >= lo) if i == 9 else sum(
            1 for w in words if lo <= w['difficulty'] < hi)
        diff_buckets_detailed.append({'label': f'{lo:.1f}', 'lo': lo, 'hi': hi, 'count': cnt,
                                      'desirable': lo < 0.35 and hi > 0.15})

    efficiency_timeline = []
    for r in studylog:
        reviewed = r['wordsReviewed']
        e, g, h, a = r['scoreEASY'], r['scoreGOOD'], r['scoreHARD'], r['scoreAGAIN']
        scored = e + g + h + a
        efficiency_timeline.append({
            'date': r['date'], 'reviewed': reviewed,
            'efficiency': round((e + g) / scored, 3) if scored and not r['scoreUnknown'] else None,
            'quality': round((e + g * 0.8 + h * 0.7 + a * 0.5) / scored, 3) if scored and not r['scoreUnknown'] else None,
        })
    for i, row in enumerate(efficiency_timeline):
        day = _parse_ymd(row['date'])
        window = [r for r in studylog
                  if 0 <= (day - _parse_ymd(r['date'])).days <= 6 and not r['scoreUnknown']]
        e, g, h, a = _score_totals(window)
        scored = e + g + h + a
        row['quality7'] = round((e + g * 0.8 + h * 0.7 + a * 0.5) / scored, 3) if scored else None

    expansion_buckets = [('0.0-0.1', 0.0, 0.1), ('0.1-0.2', 0.1, 0.2), ('0.2-0.3', 0.2, 0.3),
                         ('0.3-0.4', 0.3, 0.4), ('0.4-0.5', 0.4, 0.5), ('0.5+', 0.5, float('inf'))]
    expansion_curve = []
    for label, lo, hi in expansion_buckets:
        vals = sorted(w['daysBetweenReviews'] for w in rated if lo <= w['difficulty'] < hi)
        if vals:
            expansion_curve.append({'label': label, 'avgInterval': round(sum(vals) / len(vals), 1),
                                    'medianInterval': round(vals[len(vals) // 2], 1), 'count': len(vals)})

    weekday_names = ['周一', '周二', '周三', '周四', '周五', '周六', '周日']
    weekly_data = defaultdict(lambda: [0, 0, 0, 0, 0])  # easy/good/hard/again/words
    last_day = None
    for r in studylog:
        dt = _parse_ymd(r['date'])
        if dt is None:
            continue
        if last_day is None or dt > last_day:
            last_day = dt
        key = (dt.strftime('%Y-W%W'), dt.weekday())
        if not r['scoreUnknown']:
            for i, k in enumerate(('scoreEASY', 'scoreGOOD', 'scoreHARD', 'scoreAGAIN')):
                weekly_data[key][i] += r[k]
        weekly_data[key][4] += r['wordsReviewed']
    rhythm_matrix = []
    if last_day is not None:
        monday = last_day - timedelta(days=last_day.weekday())
        for k in range(7, -1, -1):
            week = (monday - timedelta(days=7 * k)).strftime('%Y-W%W')
            row = {'week': week}
            for wd in range(7):
                e, g, h, a, words_count = weekly_data.get((week, wd), (0, 0, 0, 0, 0))
                scored = e + g + h + a
                row[weekday_names[wd]] = words_count
                row[weekday_names[wd] + 'Accuracy'] = round((e + g) / scored * 100, 1) if scored else None
            rhythm_matrix.append(row)

    def _severity(w):
        return (1.0 - w['lastScore']) * 0.65 + min(1.0, w['difficulty'] / 0.5) * 0.35
    lapsed = [w for w in rated if is_stubborn(w)]
    hard_words = sorted(lapsed, key=lambda x: (-_severity(x), x['daysBetweenReviews']))[:15]
    hard_list = []
    for w in hard_words:
        reasons = []
        if w['lastScore'] < 0.8:
            reasons.append('最近 Again/Hard')
        if w['difficulty'] >= STUBBORN_HARD:
            reasons.append('难度≥0.45')
        hard_list.append({'word': w['headWord'], 'pos': w.get('pos') or '',
                          'tranCN': w.get('tranCN') or '', 'difficulty': round(w['difficulty'], 4),
                          'interval': round(w['daysBetweenReviews'], 1),
                          'score': round(w['lastScore'], 2), 'status': w['status'],
                          'book': w.get('book', ''), 'reason': ' · '.join(reasons)})

    intervals = sorted(w['daysBetweenReviews'] for w in rated)
    passed = sum(1 for w in rated if w['lastScore'] >= 0.8)
    summary = {
        'matureCount': len(rated),
        'retention': round(passed / len(rated) * 100, 1) if rated else 0,
        'weakCount': len(lapsed),
        'medianInterval': round(intervals[len(intervals) // 2], 1) if intervals else 0,
        'learningCount': sum(1 for w in words if int(w.get('status') or 0) != 5),
    }
    return {
        'forgettingData': forgetting_data, 'bjorkPoints': stability_points,
        'diffBucketsDetailed': diff_buckets_detailed, 'desirableZone': {'lo': 0.15, 'hi': 0.35},
        'efficiencyTimeline': efficiency_timeline, 'expansionCurve': expansion_curve,
        'rhythmMatrix': rhythm_matrix, 'hardWords': hard_list, 'weekdayNames': weekday_names,
        'totalWords': len(words), 'totalStudyDays': len(studylog), 'lapseCount': len(lapsed),
        'bookCount': len({w.get('book', '') for w in words}), 'summary': summary,
    }


def _empty_page2():
    return {
        'forgettingData': [], 'bjorkPoints': [], 'diffBucketsDetailed': [],
        'desirableZone': {'lo': 0.15, 'hi': 0.35}, 'efficiencyTimeline': [], 'expansionCurve': [],
        'rhythmMatrix': [], 'hardWords': [],
        'weekdayNames': ['周一', '周二', '周三', '周四', '周五', '周六', '周日'],
        'totalWords': 0, 'totalStudyDays': 0, 'lapseCount': 0, 'bookCount': 0,
        'summary': {'matureCount': 0, 'retention': 0, 'weakCount': 0, 'medianInterval': 0, 'learningCount': 0},
    }


def generate_html(data_json, vue_path, chart_path):
    tpl_path = os.path.join(_SCRIPT_DIR, 'dashboard.template.html')
    if not os.path.exists(tpl_path):
        tpl_path = os.path.join(_SCRIPT_DIR, '..', 'Tools', 'dashboard.template.html')
    with open(tpl_path, 'r', encoding='utf-8') as f:
        template = f.read()
    with open(vue_path, 'r', encoding='utf-8') as f:
        vue_js = f.read()
    with open(chart_path, 'r', encoding='utf-8') as f:
        chart_js = f.read()
    inline_block = '<script>\n' + vue_js + '\n</script>\n<script>\n' + chart_js + '\n</script>'
    template = template.replace('<!-- VUE_INLINE -->', inline_block)
    return template.replace('___DATA_JSON___', data_json)


def main():
    print('[*] ToastFish Dashboard Generator')
    print(f'   数据库: {DB_PATH}')
    print(f'   输出: {OUTPUT_PATH}')
    if not os.path.exists(DB_PATH):
        print(f'[ERROR] 数据库未找到: {DB_PATH}')
        sys.exit(1)
    conn = get_db()
    try:
        studylog, global_config, counts, words, all_words, book_stats, current_book = read_all_data(conn)
        essay_logs = read_essay_logs(conn)
        wrong_book = compute_wrong_words(essay_logs, conn)
    finally:
        conn.close()

    print(f'   StudyLog: {len(studylog)} 条记录')
    print(f'   当前词书已学词: {len(words)} 条 ({current_book})')
    print(f'   全部词库已学词: {len(all_words)} 条 (按 headWord 去重)')
    print(f'   EssayLog: {len(essay_logs)} 条记录')

    page1 = compute_page1(studylog, all_words, counts, book_stats, current_book, words)
    page2 = compute_page2(studylog, all_words)
    page2['currentScope'] = compute_page2(studylog, words)
    print(f'   记忆保持率: {page1["hero"]["value"]}% · 今日待复习: {page1["kpis"][0]["value"]}')
    print(f'   错词本: {wrong_book["distinct"]} 个目标词 / 共错 {wrong_book["total"]} 次 '
          f'(跳过非目标答案 {wrong_book["skipped"]} 个)')

    dashboard_data = {
        'page1': page1, 'page2': page2, 'essayLogs': essay_logs,
        'wrongWords': wrong_book['words'], 'wrongTotal': wrong_book['total'],
        'wrongSkipped': wrong_book['skipped'],
        'meta': {
            'generatedAt': datetime.now().strftime('%Y-%m-%d %H:%M:%S'),
            'currentBook': current_book, 'currentBookDisplay': BOOK_NAMES.get(current_book, current_book),
            'bookCount': len(book_stats), 'totalStudyLogs': len(studylog),
            'totalWords': len(words), 'totalWordsAll': len(all_words),
        }
    }
    data_json = json.dumps(dashboard_data, ensure_ascii=False, separators=(',', ':'))
    vue_path = os.path.join(_RES_DIR, 'vue.min.js')
    chart_path = os.path.join(_RES_DIR, 'chart.min.js')
    if not os.path.exists(vue_path) or not os.path.exists(chart_path):
        print('[ERROR] JS 库文件缺失，请确保 vue.min.js 和 chart.min.js 在 Resources 目录')
        sys.exit(1)
    html = generate_html(data_json, vue_path, chart_path)
    os.makedirs(os.path.dirname(OUTPUT_PATH), exist_ok=True)
    with open(OUTPUT_PATH, 'w', encoding='utf-8') as f:
        f.write(html)
    print(f'[OK] 已生成: {OUTPUT_PATH} ({os.path.getsize(OUTPUT_PATH) / 1024:.0f} KB)')
    _ensure_api_server()


def _ensure_api_server():
    port = 8765
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        s.connect(('127.0.0.1', port))
        s.close()
        return
    except (ConnectionRefusedError, OSError):
        s.close()
    api_script = os.path.join(_SCRIPT_DIR, 'essay_api.py')
    if not os.path.exists(api_script):
        print('[!] essay_api.py 未找到，删除功能不可用')
        return
    try:
        if sys.platform == 'win32':
            subprocess.Popen([sys.executable, api_script],
                             creationflags=subprocess.CREATE_NO_WINDOW | subprocess.DETACHED_PROCESS,
                             close_fds=True)
        else:
            subprocess.Popen([sys.executable, api_script], stdout=subprocess.DEVNULL,
                             stderr=subprocess.DEVNULL, start_new_session=True)
        print(f'[*] API 服务器已启动 (localhost:{port})')
    except Exception as e:
        print(f'[!] API 服务器启动失败: {e}')


if __name__ == '__main__':
    main()
