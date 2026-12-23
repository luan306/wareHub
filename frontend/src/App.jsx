import { lazy } from 'react';
import { Routes, Route, Navigate } from 'react-router-dom';
import { AuthProvider, useAuth } from './context/AuthContext';
import { PrintQueueProvider } from './context/PrintQueueContext';
import { ConnectionProvider } from './context/ConnectionContext';
import { PrintLabelsProvider } from './context/PrintLabelsContext';
import { ConnectionStatus } from './components/ConnectionStatus';
import { ProtectedRoute } from './components/ProtectedRoute';
import { Layout } from './components/Layout';
import { Login } from './pages/Login';

// Tách mỗi trang thành chunk riêng: trang đăng nhập / trang đầu tải nhanh hơn,
// các trang lớn (phiếu bàn giao, mượn, trang admin) chỉ tải khi mở tới.
// Sau khi deploy bản mới, tên file chunk cũ không còn → tải lại trang 1 lần để lấy index.html mới.
const page = (load, name) => lazy(() => load().then(
  (module) => { sessionStorage.removeItem('chunk-reload'); return { default: module[name] }; },
  (error) => {
    if (!sessionStorage.getItem('chunk-reload')) {
      sessionStorage.setItem('chunk-reload', '1');
      window.location.reload();
      return new Promise(() => {});
    }
    throw error;
  },
));
const Devices = page(() => import('./pages/Devices'), 'Devices');
const Handovers = page(() => import('./pages/Handovers'), 'Handovers');
const Loans = page(() => import('./pages/Loans'), 'Loans');
const DeviceHistory = page(() => import('./pages/DeviceHistory'), 'DeviceHistory');
const Users = page(() => import('./pages/Users'), 'Users');
const PrintTemplates = page(() => import('./pages/PrintTemplates'), 'PrintTemplates');

function LoginRoute() {
  const { user } = useAuth();
  return user ? <Navigate to="/thiet-bi" replace /> : <Login />;
}

export default function App() {
  return (
    <AuthProvider>
      <ConnectionProvider>
      <ConnectionStatus />
      <PrintLabelsProvider>
      <PrintQueueProvider>
        <Routes>
          <Route path="/login" element={<LoginRoute />} />

          <Route
            element={
              <ProtectedRoute>
                <Layout />
              </ProtectedRoute>
            }
          >
            <Route path="/thiet-bi" element={<Devices />} />
            <Route path="/phieu-ban-giao" element={<Handovers />} />
            <Route path="/muon-thiet-bi" element={<Loans />} />
            <Route
              path="/lich-su-sua"
              element={
                <ProtectedRoute adminOnly>
                  <DeviceHistory />
                </ProtectedRoute>
              }
            />
            <Route
              path="/nguoi-dung"
              element={
                <ProtectedRoute adminOnly>
                  <Users />
                </ProtectedRoute>
              }
            />
            <Route
              path="/mau-in"
              element={
                <ProtectedRoute adminOnly>
                  <PrintTemplates />
                </ProtectedRoute>
              }
            />
          </Route>

          <Route path="*" element={<Navigate to="/thiet-bi" replace />} />
        </Routes>
      </PrintQueueProvider>
      </PrintLabelsProvider>
      </ConnectionProvider>
    </AuthProvider>
  );
}
