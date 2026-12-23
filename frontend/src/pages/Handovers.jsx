import { Fragment, useCallback, useEffect, useRef, useState } from 'react';
import { createPortal, flushSync } from 'react-dom';
import { api } from '../api/client';
import { useAuth } from '../context/AuthContext';
import { HandoverModal, HandoverSheet, AttachmentSheet, buildHandoverData, hasPrintedAttachments, NewHandoverPicker } from '../components/HandoverSheet';
import { Pager } from '../components/Pager';
import { useT } from '../i18n';
import { useReconnect } from '../context/ConnectionContext';
import { printHandoverSheets } from '../utils/printPageSize';

function formatDateTime(value, locale) {
  if (!value) return '—';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleString(locale, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' });
}

export function Handovers() {
  const { isAdmin } = useAuth();
  const { t, locale } = useT();
  const [items, setItems] = useState([]);
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(25);
  const [total, setTotal] = useState(0);
  const [totalPages, setTotalPages] = useState(1);
  const [search, setSearch] = useState('');
  const [kind, setKind] = useState('');
  const [sync, setSync] = useState('pending');
  const [syncingIds, setSyncingIds] = useState(() => new Set());
  const [notice, setNotice] = useState('');
  const [syncReport, setSyncReport] = useState([]);
  const [error, setError] = useState('');
  const [selected, setSelected] = useState(() => new Map());
  const [openItem, setOpenItem] = useState(null);
  const [printItems, setPrintItems] = useState(null);
  const [newDevicePickerOpen, setNewDevicePickerOpen] = useState(false);
  const [newHandoverDevice, setNewHandoverDevice] = useState(null);
  const requestVersion = useRef(0);

  const fetchItems = useCallback(async () => {
    const version = ++requestVersion.current;
    setError('');
    try {
      const data = await api.get('/handovers', { search, kind: kind || undefined, sync: sync || undefined, page, pageSize });
      if (version !== requestVersion.current) return;
      setItems(data.handovers);
      setTotal(data.total);
      setTotalPages(data.total_pages);
      if (data.handovers.length === 0 && page > data.total_pages) setPage(data.total_pages);
    } catch (err) {
      if (version === requestVersion.current) setError(err.message);
    }
  }, [search, kind, sync, page, pageSize]);

  useEffect(() => {
    const timer = setTimeout(fetchItems, 250);
    return () => clearTimeout(timer);
  }, [fetchItems]);

  useReconnect(fetchItems);

  function toggleOne(item) {
    setSelected((previous) => {
      const next = new Map(previous);
      if (next.has(item.id)) next.delete(item.id); else next.set(item.id, item);
      return next;
    });
  }

  const allOnPageSelected = items.length > 0 && items.every((item) => selected.has(item.id));

  function toggleAll() {
    setSelected((previous) => {
      const next = new Map(previous);
      items.forEach((item) => { if (allOnPageSelected) next.delete(item.id); else next.set(item.id, item); });
      return next;
    });
  }

  async function handleDelete(item) {
    if (!confirm(t('hvp.confirmDelete', { no: item.no, name: item.full_name ? ` (${item.full_name})` : '' }))) return;
    try {
      await api.del(`/handovers/${item.id}`);
      setSelected((previous) => { const next = new Map(previous); next.delete(item.id); return next; });
      fetchItems();
    } catch (err) {
      setError(err.message);
    }
  }

  async function syncItems(list) {
    const targets = list.filter((item) => !syncingIds.has(item.id));
    if (targets.length === 0) return;
    setError(''); setNotice(''); setSyncReport([]);
    setSyncingIds((previous) => { const next = new Set(previous); targets.forEach((item) => next.add(item.id)); return next; });
    let ok = 0;
    const errors = [];
    const skipped = [];
    const reports = [];
    const CONCURRENCY = 3;
    let cursor = 0;
    const worker = async () => {
      while (cursor < targets.length) {
        const item = targets[cursor++];
        try {
          const result = await api.post(`/handovers/${item.id}/sync-glpi`, {});
          ok += 1;
          if (result?.skipped?.length) skipped.push(...result.skipped);
          reports.push({ no: item.no, devices: result?.devices || [], skipped: result?.skipped || [] });
        } catch (err) {
          errors.push(`${item.no}: ${err.message}`);
        }
      }
    };
    await Promise.all(Array.from({ length: Math.min(CONCURRENCY, targets.length) }, worker));
    setSyncingIds((previous) => { const next = new Set(previous); targets.forEach((item) => next.delete(item.id)); return next; });
    setSelected(new Map());
    const skippedText = skipped.length > 0 ? t('hvp.syncSkipped', { codes: skipped.join(', ') }) : '';
    if (errors.length > 0) setError(t('hvp.syncPartial', { ok, fail: errors.length, errors: errors.join(' | ') }) + skippedText);
    else setNotice(t('hvp.syncDone', { ok }) + skippedText);
    setSyncReport(reports.sort((a, b) => a.no.localeCompare(b.no, undefined, { numeric: true })));
    fetchItems();
  }

  function printSelected() {
    const chosen = [...selected.values()].sort((a, b) => a.no.localeCompare(b.no, undefined, { numeric: true }));
    if (chosen.length === 0) return;
    flushSync(() => setPrintItems(chosen));
    printHandoverSheets(() => setPrintItems(null));
  }

  return (
    <div>
      <div className="page-head manage-head">
        <h2>{t('hvp.title')}</h2>
        <div className="manage-actions">
          <button className="btn-secondary" type="button" onClick={() => setNewDevicePickerOpen(true)}>{t('hvp.newSlip')}</button>
          <button className="btn-primary" type="button" onClick={printSelected} disabled={selected.size === 0}>
            {selected.size > 0 ? t('hvp.printSelected', { count: selected.size }) : t('hvp.printSelectedNone')}
          </button>
          {selected.size > 0 && <button className="btn-secondary" type="button" onClick={() => syncItems([...selected.values()])}>{t('hvp.syncSelected', { count: selected.size })}</button>}
          {selected.size > 0 && <button className="btn-secondary" type="button" onClick={() => setSelected(new Map())}>{t('hvp.clearSelection')}</button>}
        </div>
      </div>

      <div className="toolbar">
        <input
          placeholder={t('hvp.search')}
          value={search}
          onChange={(event) => { setPage(1); setSearch(event.target.value); }}
        />
        <div className="hv-kind-tabs" role="group" aria-label={t('hvp.allKinds')}>
          {[['', 'hvp.allKinds'], ['computer', 'hvp.kindComputer'], ['phone', 'hvp.kindPhone']].map(([value, key]) => (
            <button key={value || 'all'} type="button" className={kind === value ? 'active' : ''} onClick={() => { setPage(1); setKind(value); }}>
              {t(key)}
            </button>
          ))}
        </div>
      </div>
      <div className="hv-kind-tabs" role="group" style={{ marginBottom: 12 }}>
        {[['pending', 'hvp.syncTabPending'], ['synced', 'hvp.syncTabSynced'], ['', 'hvp.syncTabAll']].map(([value, key]) => (
          <button key={value || 'all'} type="button" className={sync === value ? 'active' : ''} onClick={() => { setPage(1); setSync(value); }}>
            {t(key)}
          </button>
        ))}
      </div>
      {error && <div className="error-box">{error}</div>}
      {notice && <div className="notice-box">{notice}</div>}
      {syncReport.length > 0 && (
        <div className="notice-box">
          <strong>{t('hvp.syncRepTitle')}</strong>
          <ul style={{ margin: '6px 0 8px', paddingLeft: 20 }}>
            {syncReport.map((report) => (
              <li key={report.no}>
                <strong>{report.no}</strong>:{' '}
                {report.devices.map((d) => `✓ ${d.ma} (${t(`loai.${d.loai}`)}) — ${d.glpi_serial ? t('hvp.syncRepMatch') : t('hvp.syncRepNoSerial')}`).join('; ')}
                {report.skipped.length > 0 && `; ⚠ ${t('hvp.syncRepSkipped', { codes: report.skipped.join(', ') })}`}
              </li>
            ))}
          </ul>
          <button type="button" className="btn-secondary" onClick={() => setSyncReport([])}>{t('hvp.syncRepClose')}</button>
        </div>
      )}

      <div className="inventory-table-wrap">
        <table className="data-table inventory-table">
          <thead>
            <tr>
              <th><input type="checkbox" checked={allOnPageSelected} onChange={toggleAll} /></th>
              <th className="action-col">{t('hvp.col.action')}</th>
              <th>{t('hvp.col.no')}</th>
              <th>{t('hvp.col.date')}</th>
              <th>{t('hvp.col.name')}</th>
              <th>{t('hvp.col.employeeId')}</th>
              <th>{t('hvp.col.department')}</th>
              <th>{t('hvp.col.computer')}</th>
              <th>{t('hvp.col.serial')}</th>
              <th>{t('hvp.col.model')}</th>
              <th>{t('hvp.col.by')}</th>
              <th>{t('hvp.col.savedAt')}</th>
              <th>{t('hvp.col.glpi')}</th>
            </tr>
          </thead>
          <tbody>
            {items.map((item) => (
              <tr key={item.id}>
                <td><input type="checkbox" checked={selected.has(item.id)} onChange={() => toggleOne(item)} /></td>
                <td className="action-col">
                  <div className="row-actions">
                    <button type="button" className="print-now-action" onClick={() => setOpenItem(item)}>{t('hvp.openReprint')}</button>
                    {(!item.glpi_synced || item.data?.attachments?.length > 0 || item.data?.monitors?.length > 0) && <button type="button" onClick={() => syncItems([item])} disabled={syncingIds.has(item.id)}>{syncingIds.has(item.id) ? t('hvp.syncing') : t('hvp.syncNow')}</button>}
                    {isAdmin && <button type="button" onClick={() => handleDelete(item)}>{t('common.delete')}</button>}
                  </div>
                </td>
                <td className="mono" data-label={t('hvp.col.no')}>{item.no}</td>
                <td data-label={t('hvp.col.date')}>{item.data?.register_date || '—'}</td>
                <td data-label={t('hvp.col.name')}>{item.full_name || '—'}</td>
                <td data-label={t('hvp.col.employeeId')}>{item.data?.employee_id || '—'}</td>
                <td data-label={t('hvp.col.department')}>{item.data?.department || '—'}</td>
                <td data-label={t('hvp.col.computer')}>{item.data?.computer_name || '—'}</td>
                <td className="mono" data-label={t('hvp.col.serial')}>{item.device_ma || item.data?.service_tag || '—'}</td>
                <td data-label={t('hvp.col.model')}>{item.data?.model || '—'}</td>
                <td data-label={t('hvp.col.by')}>{item.printed_by || '—'}</td>
                <td data-label={t('hvp.col.savedAt')}>{formatDateTime(item.created_at, locale)}</td>
                <td data-label={t('hvp.col.glpi')}>{item.glpi_synced ? t('hvp.syncedAt', { time: formatDateTime(item.glpi_synced_at, locale) }) : '—'}</td>
              </tr>
            ))}
            {items.length === 0 && (
              <tr><td colSpan="13" className="hv-empty-row">{search ? t('hvp.emptySearch') : t('hvp.empty')}</td></tr>
            )}
          </tbody>
        </table>
      </div>

      <Pager page={page} pageSize={pageSize} total={total} totalPages={totalPages} unit={t('unit.slips')} onPage={setPage} onPageSize={(size) => { setPage(1); setPageSize(size); }} />

      {openItem && (
        <HandoverModal key={openItem.id} saved={openItem} onClose={() => { setOpenItem(null); fetchItems(); }} />
      )}

      {newDevicePickerOpen && (
        <NewHandoverPicker
          onPick={(device) => { setNewDevicePickerOpen(false); setNewHandoverDevice(device); }}
          onCancel={() => setNewDevicePickerOpen(false)}
        />
      )}
      {newHandoverDevice && (
        <HandoverModal key={`new-${newHandoverDevice.id}`} device={newHandoverDevice} onClose={() => { setNewHandoverDevice(null); fetchItems(); }} />
      )}

      {printItems && createPortal(
        <div className="handover-print-root">
          {printItems.map((item) => {
            const sheetData = { ...buildHandoverData({}), ...(item.data || {}), no: item.no };
            return (
              <Fragment key={item.id}>
                <HandoverSheet data={sheetData} />
                {hasPrintedAttachments(sheetData) && <AttachmentSheet data={sheetData} />}
              </Fragment>
            );
          })}
        </div>,
        document.body,
      )}
    </div>
  );
}
