-- ---------------------------------------------------------------------------
-- 0066. Every staff account sees, edits and deletes every memo, on any PC.
--
-- WHY (7 Dec 2026)
--     0065 let a non-manager see only the memos they made, as invoices do. The desk wants the memo
--     list the same on every PC whoever is signed in -- and the carats a memo holds can already be
--     released by any sales, manager or owner account (0061 reserve_line / release_line), so the
--     list was stricter than the holds it describes.
--
-- WHAT IT CHANGES: memo_read, memo_update and memo_delete -- any active staff account (is_staff()).
-- memo_insert is unchanged: a new memo is recorded as made by whoever saved it.
-- No row is edited. Apply after 0065. One transaction. Every check at the end must read 'ok'.
-- UNDO: re-run the policy part of 0065.
-- ---------------------------------------------------------------------------
begin;

drop policy if exists memo_read   on public.memo;
drop policy if exists memo_update on public.memo;
drop policy if exists memo_delete on public.memo;

create policy memo_read on public.memo for select to authenticated
    using (public.is_staff());
create policy memo_update on public.memo for update to authenticated
    using (public.is_staff())
    with check (public.is_staff());
create policy memo_delete on public.memo for delete to authenticated
    using (public.is_staff());

select '0066 memos readable by all staff' as check,
       case when (select pg_get_expr(polqual, polrelid) from pg_policy
                   where polrelid = 'public.memo'::regclass and polname = 'memo_read') = 'is_staff()'
            then 'ok' else 'FAILED' end as result
union all
select '0066 four policies',
       case when (select count(*) from pg_policy where polrelid = 'public.memo'::regclass) = 4 then 'ok' else 'FAILED' end;

commit;
