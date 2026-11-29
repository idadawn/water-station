import { useEffect, useId, useRef, useState } from 'react';
import type { MemberProfile, Paged } from '@kunlun/shared';
import { MatchedDeliveryContacts } from '../addresses';
import { useApi } from '../auth';
import { Dialog, useDialogs } from '../feedback';
import { Icon } from '../icons';
import { SearchInput } from '../search-input';
import type { MemberPickerProps, PickerMember } from './common';

export function useMemberResults(query: string, page: number, onSingle?: (member: MemberProfile) => void) {
  const api = useApi();
  const q = query.trim();
  const single = useRef(onSingle);
  single.current = onSingle;
  const [attempt, setAttempt] = useState(0);
  const [response, setResponse] = useState<{ q: string; page: number; result?: Paged<MemberProfile>; error?: string }>();
  useEffect(() => {
    let active = true;
    const timer = window.setTimeout(async () => {
      try {
        const result = await api.membersPage({ q, page, pageSize: 20, status: 'ACTIVE' });
        if (!active) return;
        setResponse({ q, page, result });
        if (q && result.total === 1 && result.rows[0]) single.current?.(result.rows[0]);
      } catch (e) {
        if (active) setResponse({ q, page, error: e instanceof Error ? e.message : String(e) });
      }
    }, q ? 250 : 0);
    return () => { active = false; window.clearTimeout(timer); };
  }, [api, q, page, attempt]);
  const current = response?.q === q && response.page === page ? response : undefined;
  return { result: current?.result, error: current?.error, retry: () => { setResponse(undefined); setAttempt(n => n + 1); } };
}

export function MemberIdentity({ member }: { member: PickerMember }) {
  return <>
    <span className="staff-member-avatar" aria-hidden="true">{Array.from(member.name)[0]}</span>
    <span className="staff-member-identity"><strong>{member.name}</strong>
      <small>{member.phone && <span>{member.phone}</span>}<span>{member.memberNo}</span></small>
      <MatchedDeliveryContacts addresses={member.matchedAddresses} />
    </span>
  </>;
}

export function MemberSearchList({ value, onPick }: { value?: PickerMember | null; onPick: (member: MemberProfile) => void }) {
  const [query, setQuery] = useState('');
  const [page, setPage] = useState(1);
  const { result, error, retry } = useMemberResults(query, page);
  const searchId = useId();
  const list = useRef<HTMLDivElement>(null);
  useEffect(() => { if (list.current) list.current.scrollTop = 0; }, [query, page]);
  return <div className="staff-directory">
    <label className="staff-member-search" htmlFor={searchId}><Icon name="search" />
      <SearchInput id={searchId} type="search" aria-label="搜索会员" placeholder="姓名、手机号、编号或地址"
        enterKeyHint="search" value={query} onSearch={q => { setQuery(q); setPage(1); }}
        onKeyDown={e => { if (e.key === 'Enter' && !e.nativeEvent.isComposing) { e.preventDefault(); e.currentTarget.blur(); } }} />
    </label>
    <div className="staff-directory-heading"><h3>{query.trim() ? '搜索结果' : '最近会员'}</h3>
      <span role="status">{result ? `${result.total} 位` : error ? '' : '正在查找…'}</span></div>
    <div className="staff-directory-scroll" ref={list}>
      {error && <div className="staff-search-state" role="alert"><p>{error}</p><button type="button" className="btn" onClick={retry}>重新加载</button></div>}
      {result?.total === 0 && <div className="staff-search-state" role="status"><Icon name="search" size="xl" /><b>{query.trim() ? '没有找到匹配的会员' : '暂无可办理业务的会员'}</b>
        {query.trim() && <p>可换用手机号或会员编号搜索。</p>}</div>}
      {!!result?.rows.length && <ul className="staff-member-list">{result.rows.map(m => <li key={m.id}>
        <button type="button" className="staff-member-row" onClick={() => onPick(m)} aria-current={value?.id === m.id || undefined}>
          <MemberIdentity member={m} /><Icon name={value?.id === m.id ? 'check' : 'chevron'} size="sm" />
        </button>
      </li>)}</ul>}
      {result && result.total > result.pageSize && <div className="staff-member-paging">
        <button type="button" className="btn" disabled={page === 1} onClick={() => setPage(p => p - 1)}>上一页</button>
        <small>{page} / {Math.ceil(result.total / result.pageSize)}</small>
        <button type="button" className="btn" disabled={page * result.pageSize >= result.total} onClick={() => setPage(p => p + 1)}>下一页</button>
      </div>}
    </div>
  </div>;
}

export function StaffMemberField({ id, value, onChange, disabled }: MemberPickerProps) {
  const dialogs = useDialogs();
  const choose = async () => {
    const picked = await dialogs.open<MemberProfile>(close => <Dialog title="选择会员" className="staff-directory-sheet" onClose={() => close()}>
      <MemberSearchList value={value} onPick={close} />
    </Dialog>);
    if (picked) onChange(picked);
  };
  return <button id={id} type="button" className="staff-member-row staff-member-field" aria-haspopup="dialog" disabled={disabled} onClick={choose}>
    {value ? <MemberIdentity member={value} /> : <span>选择会员</span>}<Icon name="chevron" size="sm" />
  </button>;
}
