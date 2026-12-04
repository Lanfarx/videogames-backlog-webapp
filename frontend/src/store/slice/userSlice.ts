import { createSlice, PayloadAction } from '@reduxjs/toolkit';
import type { UserProfile } from '../../types/profile';

interface UserState {
  profile: UserProfile | null;
  isProfileLoading: boolean;
  profileLoadError: string | null;
  steamPendingCount: number; // giochi Steam da importare giocati di recente: badge della libreria
  isSteamSyncing: boolean;
}

const initialState: UserState = {
  profile: null,
  isProfileLoading: false,
  profileLoadError: null,
  steamPendingCount: Number(localStorage.getItem('steamPendingCount')) || 0,
  isSteamSyncing: false,
};

const userSlice = createSlice({
  name: 'user',
  initialState,
  reducers: {
    setProfileLoading(state, action: PayloadAction<boolean>) {
      state.isProfileLoading = action.payload;
      if (action.payload) {
        state.profileLoadError = null;
      }
    },
    setUserProfile(state, action: PayloadAction<UserProfile>) {
      state.profile = action.payload;
      state.isProfileLoading = false;
      state.profileLoadError = null;
    },
    setProfileLoadError(state, action: PayloadAction<string>) {
      state.profileLoadError = action.payload;
      state.isProfileLoading = false;
    },
    setSteamSynced(state, action: PayloadAction<string>) {
      if (state.profile) state.profile.lastSteamSyncAt = action.payload;
    },
    setSteamPendingCount(state, action: PayloadAction<number>) {
      state.steamPendingCount = action.payload;
    },
    setSteamSyncing(state, action: PayloadAction<boolean>) {
      state.isSteamSyncing = action.payload;
    },
    clearUserProfile(state) {
      state.profile = null;
      state.isProfileLoading = false;
      state.profileLoadError = null;
      state.isSteamSyncing = false;
    },
  },
});

export const { setProfileLoading, setUserProfile, setProfileLoadError, setSteamSynced, setSteamPendingCount, setSteamSyncing, clearUserProfile } = userSlice.actions;
export default userSlice.reducer;