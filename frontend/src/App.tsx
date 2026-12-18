import { Routes, Route, Navigate, Outlet, useNavigate } from 'react-router-dom';
import Layout from './components/layout/Layout';
import HomePage from './pages/header/HomePage';
import LibraryPage from './pages/header/LibraryPage';
import DashboardPage from './pages/header/DashboardPage';
import SettingsPage from './pages/header/SettingsPage';
import GamePage from './pages/inner/GamePage';
import DiarioPage from './pages/inner/DiarioPage';
import ProfilePage from './pages/header/ProfilePage';
import PrivacyPage from './pages/footer/PrivacyPage';
import TermsPage from './pages/footer/TermsPage';
import ContactPage from './pages/footer/ContactPage';
import React from 'react';
import { useAppDispatch, useAppSelector } from './store/hooks';
import CatalogPage from './pages/header/CatalogPage';
import GameInfoPage from './pages/inner/GameInfoPage';
import LoginPage from './pages/auth/LoginPage';
import RegisterPage from './pages/auth/RegisterPage';
import ForgotPasswordPage from './pages/auth/ForgotPasswordPage';
import ResetPasswordPage from './pages/auth/ResetPasswordPage';
import AuthLayout from './components/auth/AuthLayout';
import { getToken } from './utils/getToken';
import { getProfile } from './store/services/profileService';
import { setUserProfile, setProfileLoading, setProfileLoadError, clearUserProfile } from './store/slice/userSlice';
import LoadingSpinner from './components/loading/LoadingSpinner';
import FriendsPage from './pages/header/FriendsPage';
import PublicProfileView from './components/friends/PublicProfileView';
import LandingPage from './pages/landing/LandingPage';
import WishlistPage from './pages/wishlist/WishlistPage';
import { ToastProvider } from './contexts/ToastContext';
import { SteamAutoSync } from './hooks/useSteamAutoSync';

const PROFILE_RETRY_DELAYS_MS = [2000, 4000, 6000];

function App() {
  const dispatch = useAppDispatch();
  const navigate = useNavigate();
  const userProfile = useAppSelector((state) => state.user.profile);
  const [profileRetryKey, setProfileRetryKey] = React.useState(0);

  // Carica il profilo all'avvio se c'è un token: su errori temporanei (es. cold-start Render 503) ritenta senza sloggare
  React.useEffect(() => {
    const token = getToken();
    if (!token || userProfile) return;

    let cancelled = false;
    let retryTimer: ReturnType<typeof setTimeout> | undefined;

    const loadProfile = async (attempt: number) => {
      if (cancelled) return;
      dispatch(setProfileLoading(true));
      try {
        const profile = await getProfile();
        if (!cancelled) dispatch(setUserProfile(profile));
      } catch (error: any) {
        if (cancelled) return;

        const status = error?.response?.status;
        if (status === 401) {
          localStorage.removeItem('token');
          sessionStorage.removeItem('token');
          dispatch(clearUserProfile());
          dispatch(setProfileLoadError('Sessione scaduta'));
          return;
        }

        const isTransient = !status || status >= 500;
        if (isTransient && attempt < PROFILE_RETRY_DELAYS_MS.length) {
          retryTimer = setTimeout(() => loadProfile(attempt + 1), PROFILE_RETRY_DELAYS_MS[attempt]);
          return;
        }

        dispatch(setProfileLoadError('Server momentaneamente non raggiungibile. Riprova tra qualche secondo.'));
      }
    };

    loadProfile(0);
    return () => {
      cancelled = true;
      if (retryTimer) clearTimeout(retryTimer);
    };
  }, [dispatch, userProfile, profileRetryKey]);

  const ProtectedRoute = () => {
    const token = getToken();
    const profile = useAppSelector((state) => state.user.profile);
    const isLoading = useAppSelector((state) => state.user.isProfileLoading);
    const loadError = useAppSelector((state) => state.user.profileLoadError);

    // Se non c'è token, reindirizza alla landing page
    if (!token) {
      return <Navigate to="/landing" />;
    }

    // Errore di rete o server non raggiungibile: conserva il token e permetti di riprovare senza forzare il login
    if (loadError) {
      return (
        <div className="min-h-screen flex items-center justify-center bg-secondary-bg p-6">
          <div className="max-w-md w-full bg-primary-bg border border-border-color rounded-xl p-6 text-center space-y-4 shadow-sm">
            <p className="text-text-primary font-medium">{loadError}</p>
            <div className="flex justify-center gap-3">
              <button
                type="button"
                onClick={() => setProfileRetryKey(k => k + 1)}
                className="px-4 py-2 rounded-lg bg-accent-primary text-white text-sm font-medium hover:opacity-90 transition-opacity"
              >
                Riprova
              </button>
              <button
                type="button"
                onClick={() => {
                  localStorage.removeItem('token');
                  sessionStorage.removeItem('token');
                  dispatch(clearUserProfile());
                  navigate('/login');
                }}
                className="px-4 py-2 rounded-lg border border-border-color text-text-secondary text-sm hover:text-text-primary transition-colors"
              >
                Torna al login
              </button>
            </div>
          </div>
        </div>
      );
    }

    // Se il profilo è ancora in caricamento, mostra spinner
    if (isLoading || (token && !profile)) {
      return <LoadingSpinner message="Caricamento profilo..." />;
    }

    // Se tutto è ok (token presente e profilo caricato), consenti l'accesso
    return <Outlet />;
  };  return (
    <ToastProvider>
      <SteamAutoSync />
      <div className="App">
        <Routes>
        {/* Landing page */}
        <Route path="/landing" element={<LandingPage />} />
          {/* Route pubbliche */}
        <Route element={<AuthLayout />}>
          <Route path="login" element={<LoginPage />} />
          <Route path="register" element={<RegisterPage />} />
          <Route path="forgot-password" element={<ForgotPasswordPage />} />
          <Route path="reset-password" element={<ResetPasswordPage />} />
          <Route path="privacy" element={<PrivacyPage />} />
          <Route path="terms" element={<TermsPage />} />
          <Route path="contact" element={<ContactPage />} />
        </Route>{/* Route protette */}
        <Route element={<ProtectedRoute />}>
          <Route element={<Layout />}>
            {/* Homepage principale su / */}
            <Route path="/" element={<HomePage />} />
            <Route path="/home" element={<Navigate to="/" replace />} />
            <Route path="/library" element={<LibraryPage />} />
            <Route path="/dashboard" element={<DashboardPage />} />           
            <Route path="/catalog" element={<CatalogPage />} />
            <Route path="/wishlist" element={<WishlistPage />} />
            <Route path="/profile" element={<ProfilePage />} />
            <Route path="/friends" element={<FriendsPage />} />
            <Route path="/profile/:userName" element={<PublicProfileView />} />
            <Route path="/diario" element={<DiarioPage />} />
            <Route path="/settings" element={<SettingsPage />} />
          
            <Route path="/privacy" element={<PrivacyPage />} />
            <Route path="/terms" element={<TermsPage />} />
            <Route path="/contact" element={<ContactPage />} />
          </Route>
            <Route path="/library/:title" element={<GamePage />} />
            <Route path="/catalog/:id" element={<GameInfoPage />} />
        </Route>          {/* Redirect predefinito: se non autenticato va alla landing, altrimenti alla homepage */}        <Route path="*" element={
          getToken() ? <Navigate to="/" /> : <Navigate to="/landing" />
        } />
      </Routes>
    </div>
    </ToastProvider>
  );
}

export default App;
