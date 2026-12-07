-- ---------------------------------------------------------------------------
-- 0065. Memos are kept in the database, so every PC shows the same memos.
--
-- WHAT THE OFFICE ASKED FOR (7 Dec 2026)
--     A memo made on one PC was listed only on that PC (it lived in a file there), while the
--     carats it holds were already held in the database for everyone. Every PC now reads,
--     edits, prints and deletes the same memos.
--
-- WHAT IT CHANGES
--   1. Table public.memo: one row per memo. client_ref is the memo's id -- the same id its
--      stock holds (stock_reservation) already carry, so nothing about the holds changes.
--      doc is the memo exactly as the app kept it in the file (lines, buyer, broker, print
--      adjustment), as JSON text.
--   2. memo_no is unique. A new memo gets the next number; a memo uploaded from a PC keeps its
--      number unless another memo already has it, then it gets the next free one.
--   3. Who sees what: the same rule as invoices -- a manager or owner sees every memo, anyone
--      else the memos they made.
--
-- WHAT IT DOES NOT CHANGE
--   * stock_reservation, reserve_line, release_line, stock and sales: untouched. No existing row
--     anywhere is edited.
--
-- The memos already saved on a PC are uploaded by the app the first time it opens Memo entry
-- after this is applied; the file is then renamed *.uploaded, not deleted.
--
-- ORDER: apply this BEFORE installing the app build that uses it.
-- One transaction. Every check at the end must read 'ok'.
-- UNDO (loses the memo list, not the holds): drop table public.memo; drop function public.memo_number();
-- ---------------------------------------------------------------------------
begin;

create table if not exists public.memo (
    client_ref  uuid primary key,
    memo_no     integer not null unique,
    doc         text not null,
    created_by  uuid not null default auth.uid() references public.profiles(id),
    created_at  timestamptz not null default now(),
    updated_at  timestamptz not null default now()
);

comment on table public.memo is
    '0065: one memo per row; doc is the app''s memo record as JSON. Its carats are held in stock_reservation under the same client_ref.';

-- The number: kept when free, otherwise the next one. Serialised so two PCs saving at the same
-- moment cannot take the same number. Definer, so it sees every memo's number, not just the
-- caller's own.
create or replace function public.memo_number()
returns trigger
language plpgsql
security definer
set search_path = public
as $$
begin
    perform pg_advisory_xact_lock(hashtext('public.memo.memo_no'));
    if new.memo_no is null or new.memo_no <= 0
       or exists (select 1 from public.memo m
                   where m.memo_no = new.memo_no and m.client_ref <> new.client_ref) then
        new.memo_no := coalesce((select max(memo_no) from public.memo), 0) + 1;
    end if;
    return new;
end;
$$;

revoke all on function public.memo_number() from public;
revoke all on function public.memo_number() from anon;

drop trigger if exists memo_number on public.memo;
create trigger memo_number before insert on public.memo
    for each row execute function public.memo_number();

drop trigger if exists memo_touch on public.memo;
create trigger memo_touch before update on public.memo
    for each row execute function public.touch_updated_at();

alter table public.memo enable row level security;

drop policy if exists memo_read   on public.memo;
drop policy if exists memo_insert on public.memo;
drop policy if exists memo_update on public.memo;
drop policy if exists memo_delete on public.memo;

create policy memo_read on public.memo for select to authenticated
    using (public.is_manager_or_owner() or created_by = auth.uid());
create policy memo_insert on public.memo for insert to authenticated
    with check (public.is_staff() and created_by = auth.uid());
create policy memo_update on public.memo for update to authenticated
    using (public.is_manager_or_owner() or created_by = auth.uid())
    with check (public.is_manager_or_owner() or created_by = auth.uid());
create policy memo_delete on public.memo for delete to authenticated
    using (public.is_manager_or_owner() or created_by = auth.uid());

revoke all on public.memo from anon;
grant select, insert, update, delete on public.memo to authenticated;

-- Checks.
select '0065 table' as check,
       case when to_regclass('public.memo') is not null then 'ok' else 'FAILED' end as result
union all
select '0065 row level security on',
       case when (select relrowsecurity from pg_class where oid = 'public.memo'::regclass) then 'ok' else 'FAILED' end
union all
select '0065 four policies',
       case when (select count(*) from pg_policy where polrelid = 'public.memo'::regclass) = 4 then 'ok' else 'FAILED' end
union all
select '0065 numbering trigger',
       case when exists (select 1 from pg_trigger where tgrelid = 'public.memo'::regclass and tgname = 'memo_number')
            then 'ok' else 'FAILED' end
union all
select '0065 anon has no access',
       case when not has_table_privilege('anon', 'public.memo', 'select') then 'ok' else 'FAILED' end;

commit;
