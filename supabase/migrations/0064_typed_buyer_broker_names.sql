-- ---------------------------------------------------------------------------
-- 0064. A buyer or broker name typed on an entry is kept on that invoice only.
--
-- WHAT THE OFFICE ASKED FOR (7 Dec 2026)
--     Typing a buyer or broker name that is not in the dropdown saves that name on that entry and
--     shows it on every page for it. It is NOT added to Master data or to any dropdown.
--
-- WHAT IT CHANGES
--   1. sales_invoice gets buyer_text and broker_text (same size as buyer.name / broker.name).
--      buyer_id may now be empty, but only when buyer_text is filled in (check constraint).
--   2. v_invoice reads buyer_name / broker_name from the master record when there is one and
--      from the typed name otherwise. Same columns, same order: every report, the Invoices page
--      and Receivables (v_receivables_ageing reads v_invoice) show the typed name unchanged.
--      The view is patched from its live definition, so nothing else in it changes.
--   3. edit_posted_invoice_named: sets the two typed names, then calls the existing
--      edit_posted_invoice unchanged, so that function's own checks (including 0061's, where
--      applied) still decide. If it refuses, the name change is rolled back with it.
--
-- WHAT IT DOES NOT CHANGE
--   * No existing invoice, line, stock movement, receipt, buyer or broker row is edited.
--     Every existing invoice keeps its buyer_id; buyer_text/broker_text start empty.
--   * post_invoice, edit_posted_invoice, the stock and sales calculations: untouched.
--
-- ORDER: apply this BEFORE installing the app build that uses it (1.6.10 or later).
-- One transaction. Every check at the end must read 'ok'.
-- UNDO (only while no invoice uses a typed buyer):
--   drop function public.edit_posted_invoice_named(bigint, date, bigint, bigint, numeric, integer, text, bigint, jsonb, text, text, text);
--   then restore v_invoice from 0058, drop constraint sales_invoice_buyer_named,
--   set buyer_id not null, drop columns buyer_text, broker_text.
-- ---------------------------------------------------------------------------
begin;

-- 1. The typed names.
alter table public.sales_invoice
    add column if not exists buyer_text  varchar(120),
    add column if not exists broker_text varchar(120);

alter table public.sales_invoice alter column buyer_id drop not null;

alter table public.sales_invoice drop constraint if exists sales_invoice_buyer_named;
alter table public.sales_invoice add constraint sales_invoice_buyer_named
    check (buyer_id is not null or nullif(btrim(buyer_text), '') is not null);

comment on column public.sales_invoice.buyer_text is
    '0064: a buyer name typed on this invoice only, used when buyer_id is empty. Not a Master data buyer.';
comment on column public.sales_invoice.broker_text is
    '0064: a broker name typed on this invoice only, used when broker_id is empty. Not a Master data broker.';

-- 2. v_invoice: the master name, or the typed one.
do $$
declare
    d text := pg_get_viewdef('public.v_invoice'::regclass);
begin
    if position('buyer_text' in d) > 0 then
        return;                                            -- already applied
    end if;
    if position('JOIN buyer b ON' in d) = 0
       or position('b.name AS buyer_name' in d) = 0
       or position('br.name AS broker_name' in d) = 0 then
        raise exception '0064: v_invoice is not shaped as expected. Nothing was changed.';
    end if;

    if position('LEFT JOIN buyer b ON' in d) = 0 then
        d := replace(d, 'JOIN buyer b ON', 'LEFT JOIN buyer b ON');
    end if;
    d := replace(d, 'br.name AS broker_name',
                    '(COALESCE(br.name, i.broker_text))::character varying(120) AS broker_name');
    d := replace(d, 'b.name AS buyer_name',
                    '(COALESCE(b.name, i.buyer_text))::character varying(120) AS buyer_name');

    execute 'create or replace view public.v_invoice as ' || d;
end $$;

-- 3. Correcting a posted invoice with typed names.
create or replace function public.edit_posted_invoice_named(
    p_invoice_id bigint, p_invoice_date date, p_buyer_id bigint, p_broker_id bigint,
    p_broker_pct numeric, p_terms_days integer, p_doc_type text, p_currency_id bigint,
    p_lines jsonb, p_reason text,
    p_buyer_text text default null, p_broker_text text default null)
returns jsonb
language plpgsql
security definer
set search_path = public
as $$
begin
    -- Before the edit, so its own header update meets the check constraint. A refusal inside
    -- edit_posted_invoice raises, and this update is rolled back with it.
    update public.sales_invoice
       set buyer_text  = case when p_buyer_id  is null then nullif(btrim(coalesce(p_buyer_text,  '')), '') end,
           broker_text = case when p_broker_id is null then nullif(btrim(coalesce(p_broker_text, '')), '') end
     where invoice_id = p_invoice_id
       and status = 'POSTED';

    return public.edit_posted_invoice(p_invoice_id, p_invoice_date, p_buyer_id, p_broker_id,
                                      p_broker_pct, p_terms_days, p_doc_type, p_currency_id,
                                      p_lines, p_reason);
end;
$$;

revoke all on function public.edit_posted_invoice_named(bigint, date, bigint, bigint, numeric, integer, text, bigint, jsonb, text, text, text) from public;
revoke all on function public.edit_posted_invoice_named(bigint, date, bigint, bigint, numeric, integer, text, bigint, jsonb, text, text, text) from anon;
grant execute on function public.edit_posted_invoice_named(bigint, date, bigint, bigint, numeric, integer, text, bigint, jsonb, text, text, text) to authenticated;

-- Checks.
select '0064 columns' as check,
       case when (select count(*) from information_schema.columns
                   where table_schema = 'public' and table_name = 'sales_invoice'
                     and column_name in ('buyer_text', 'broker_text')) = 2 then 'ok' else 'FAILED' end as result
union all
select '0064 buyer_id optional',
       case when (select is_nullable from information_schema.columns
                   where table_schema = 'public' and table_name = 'sales_invoice'
                     and column_name = 'buyer_id') = 'YES' then 'ok' else 'FAILED' end
union all
select '0064 v_invoice reads typed names',
       case when pg_get_viewdef('public.v_invoice'::regclass) like '%buyer_text%'
             and pg_get_viewdef('public.v_invoice'::regclass) like '%broker_text%'
             and pg_get_viewdef('public.v_invoice'::regclass) like '%LEFT JOIN buyer b%' then 'ok' else 'FAILED' end
union all
select '0064 every invoice still shows a buyer',
       case when not exists (select 1 from public.v_invoice where buyer_name is null) then 'ok' else 'FAILED' end
union all
select '0064 wrapper exists',
       case when to_regprocedure('public.edit_posted_invoice_named(bigint, date, bigint, bigint, numeric, integer, text, bigint, jsonb, text, text, text)') is not null
            then 'ok' else 'FAILED' end;

commit;
