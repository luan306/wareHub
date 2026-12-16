import { useState } from 'react';
import { usePrintQueue } from '../context/PrintQueueContext';
import { LabelPreview } from '../components/LabelPreview';
import { api } from '../api/client';
import { isoToday } from '../utils/date';

export function PrintQueue() {
  const { queue, removeDevice, clearQueue } = usePrintQueue();
  const [printing, setPrinting] = useState(false);
  const [error, setError] = useState('');
  const [printDate, setPrintDate] = useState(isoToday);

  async function handlePrintAll() {
    setError('');
    setPrinting(true);
    try {
      await api.post('/print', { deviceIds: queue.map((d) => d.id) });
      window.print();
      clearQueue();
    } catch (err) {
      setError(err.message);
    } finally {
      setPrinting(false);
    }
  }

  return (
    <div>
      <div className="page-head">
        <h2>Hàng đợi in tem</h2>
        <div className="print-actions">
          <button onClick={clearQueue} disabled={queue.length === 0}>Xoá hết</button>
          <button className="btn-primary" onClick={handlePrintAll} disabled={queue.length === 0 || printing}>
            {printing ? 'Đang xử lý...' : 'In tất cả'}
          </button>
        </div>
      </div>

      {error && <div className="error-box">{error}</div>}

      {queue.length > 0 && (
        <div className="print-label-form">
          <label htmlFor="queue-print-date">Ngày in mã QR</label>
          <div className="print-date-input">
            <input id="queue-print-date" type="date" value={printDate} onChange={(e) => setPrintDate(e.target.value)} />
          </div>
        </div>
      )}

      {queue.length === 0 && (
        <div className="empty-state">
          Chưa có tem nào trong hàng đợi. Sang trang "Thiết bị" để chọn thiết bị cần in.
        </div>
      )}

      {queue.length > 0 && (
        <div className="label-grid">
          {queue.map((d) => (
            <QueueCard key={d.id} device={{ ...d, registered_at: printDate }} onRemove={() => removeDevice(d.id)} />
          ))}
        </div>
      )}

      <div id="print-area">
        {queue.map((d) => (
          <LabelPreview key={d.id} device={{ ...d, registered_at: printDate }} printMode />
        ))}
      </div>
    </div>
  );
}

function QueueCard({ device, onRemove }) {
  return (
    <div className="label-card">
      <button className="del" title="Bỏ khỏi hàng đợi" onClick={onRemove}>×</button>
      <LabelPreview device={device} />
    </div>
  );
}
