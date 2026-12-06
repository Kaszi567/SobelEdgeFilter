// ============================================================
// Temat:      Wykrywanie krawędzi filtrem Sobela (C# vs ASM x64 AVX2)
// Opis:       Okno główne aplikacji WPF. Wczytuje obraz z dysku,
//             konwertuje go do skali szarości (1 bajt na piksel),
//             dynamicznie ładuje bibliotekę C# (SobelLibCs.dll)
//             i ASM (SobelLibAsm.dll), uruchamia wybraną z nich
//             zadaną liczbę razy, mierzy czas samego algorytmu
//             i zapisuje pomiary do pliku CSV.
//             Algorytm: dla każdego piksela liczone są gradienty
//             Gx i Gy maskami Sobela 3x3, G = |Gx| + |Gy|,
//             wynik = 255 gdy G >= próg, inaczej 0.
// Autor:      Dawid Kasza
// Rok/sem.:   2026, semestr 5
// Data:       23.10–03.12.2026
// Wersje:
//   v0.1  23.10.2026  Dawid  szkielet, test wywołania DLL ASM
//   v0.2  29.10.2026  Dawid  wczytywanie obrazu, konwersja Gray8
//   v0.3  03.12.2026  Dawid  dynamiczne ładowanie DLL C#/ASM, wybór
//                            biblioteki, próg, liczba powtórzeń,
//                            pasek postępu, pomiar czasu, zapis CSV,
//                            walidacja danych wejściowych
// ============================================================

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace SobelEdgeFilter
{
    /// <summary>
    /// Wspólny typ funkcji filtru Sobela, pod który podpinamy bibliotekę C# i ASM.
    /// src: obraz Gray8, width*height bajtów (0..255); dst: wynik, width*height bajtów (0 lub 255);
    /// width, height: 3..16384; threshold: 0..2040.
    /// </summary>
    public delegate void SobelFunc(byte[] src, byte[] dst, int width, int height, int threshold);

    /// <summary>
    /// Okno główne: wczytywanie obrazu, dynamiczne ładowanie bibliotek C# i ASM,
    /// uruchamianie filtru Sobela z pomiarem czasu i zapisem wyników do CSV.
    /// </summary>
    public partial class MainWindow : Window
    {
        /// <summary>Typ procedury SobelAsm z DLL-ki ASM. Tablice trafiają do ASM jako adresy pierwszych elementów (RCX, RDX).</summary>
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void SobelAsmNative(byte[] src, [In, Out] byte[] dst, int width, int height, int threshold);

        /// <summary>Zakres progu: G = |Gx| + |Gy| przyjmuje wartości 0..2040.</summary>
        private const int ThresholdMin = 0, ThresholdMax = 2040;

        /// <summary>Zakres liczby powtórzeń jednego pomiaru.</summary>
        private const int RunsMin = 1, RunsMax = 1000;

        /// <summary>Zakres wymiarów obrazu akceptowany przez obie biblioteki (piksele).</summary>
        private const int SizeMin = 3, SizeMax = 16384;

#if DEBUG
        /// <summary>Konfiguracja kompilacji zapisywana razem z pomiarem (Debug/Release).</summary>
        private const string BuildConfig = "Debug";
#else
        /// <summary>Konfiguracja kompilacji zapisywana razem z pomiarem (Debug/Release).</summary>
        private const string BuildConfig = "Release";
#endif

        /// <summary>Wczytany obraz w skali szarości, width*height bajtów (0..255). Null, gdy nic nie wczytano.</summary>
        private byte[]? _gray;

        /// <summary>Szerokość i wysokość wczytanego obrazu w pikselach (1..16384).</summary>
        private int _w, _h;

        /// <summary>Filtr z biblioteki C#; null, jeśli DLL się nie załadowała.</summary>
        private SobelFunc? _sobelCs;

        /// <summary>Filtr z biblioteki ASM; null, jeśli DLL się nie załadowała albo brak AVX2.</summary>
        private SobelFunc? _sobelAsm;

        /// <summary>Uchwyt załadowanej SobelLibAsm.dll (IntPtr.Zero, gdy nie załadowano).</summary>
        private IntPtr _asmHandle;

        /// <summary>Konstruktor: tworzy kontrolki z XAML i ładuje obie biblioteki.</summary>
        public MainWindow()
        {
            InitializeComponent();
            LoadLibraries();
        }

        /// <summary>
        /// Dynamicznie ładuje obie biblioteki z folderu programu. Biblioteka, której nie da się
        /// załadować, zostaje wyłączona w GUI, a program działa dalej z drugą.
        /// </summary>
        private void LoadLibraries()
        {
            string dir = AppContext.BaseDirectory;
            var errors = new List<string>();

            // C#: wczytanie zestawu z pliku i odszukanie metody SobelCs.Apply przez refleksję
            try
            {
                Assembly lib = Assembly.LoadFrom(Path.Combine(dir, "SobelLibCs.dll"));
                MethodInfo apply = lib.GetType("SobelLibCs.SobelCs", throwOnError: true)!
                                      .GetMethod("Apply", BindingFlags.Public | BindingFlags.Static)
                                   ?? throw new MissingMethodException("SobelCs.Apply");
                _sobelCs = apply.CreateDelegate<SobelFunc>();
            }
            catch (Exception ex)
            {
                RbCs.IsEnabled = false;
                errors.Add("C#: " + ex.Message);
            }

            // ASM: załadowanie DLL i pobranie adresu eksportowanej procedury SobelAsm
            try
            {
                if (!Avx2.IsSupported)
                    throw new PlatformNotSupportedException("procesor nie obsługuje AVX2");

                _asmHandle = NativeLibrary.Load(Path.Combine(dir, "SobelLibAsm.dll"));
                IntPtr proc = NativeLibrary.GetExport(_asmHandle, "SobelAsm");
                SobelAsmNative native = Marshal.GetDelegateForFunctionPointer<SobelAsmNative>(proc);
                _sobelAsm = (s, d, width, height, t) => native(s, d, width, height, t);
            }
            catch (Exception ex)
            {
                RbAsm.IsEnabled = false;
                errors.Add("ASM: " + ex.Message);
            }

            if (_sobelCs == null && _sobelAsm != null)
                RbAsm.IsChecked = true;   // jedyna działająca biblioteka

            if (errors.Count > 0)
                MessageBox.Show("Nie udało się załadować biblioteki:\n" + string.Join("\n", errors),
                                "Biblioteki", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        /// <summary>
        /// Konwertuje obraz do skali szarości: 1 bajt na piksel, układ y*width + x.
        /// </summary>
        /// <param name="img">Obraz wejściowy w dowolnym formacie pikseli.</param>
        /// <param name="w">Wyjście: szerokość obrazu w pikselach.</param>
        /// <param name="h">Wyjście: wysokość obrazu w pikselach.</param>
        /// <returns>Tablica w*h bajtów, wartości 0 (czarny) .. 255 (biały).</returns>
        private static byte[] ToGray(BitmapSource img, out int w, out int h)
        {
            // WPF sam przelicza kolory na odcienie szarości przy konwersji do Gray8
            var gray = new FormatConvertedBitmap(img, PixelFormats.Gray8, null, 0);
            w = gray.PixelWidth;
            h = gray.PixelHeight;

            var data = new byte[w * h];
            gray.CopyPixels(data, w, 0);   // stride = w, bo 1 bajt na piksel
            return data;
        }

        /// <summary>
        /// Tworzy obraz do wyświetlenia z tablicy bajtów w skali szarości.
        /// </summary>
        /// <param name="data">Piksele, w*h bajtów, wartości 0..255.</param>
        /// <param name="w">Szerokość w pikselach, 1..16384.</param>
        /// <param name="h">Wysokość w pikselach, 1..16384.</param>
        /// <returns>Obraz w formacie Gray8 gotowy do przypisania do kontrolki Image.</returns>
        private static BitmapSource FromGray(byte[] data, int w, int h)
        {
            return BitmapSource.Create(w, h, 96, 96, PixelFormats.Gray8, null, data, w);
        }

        /// <summary>
        /// Obsługa przycisku „Wczytaj obraz”: wybór pliku, wczytanie, konwersja i wyświetlenie.
        /// Błędny plik nie przerywa działania programu, tylko pokazuje komunikat.
        /// </summary>
        private void BtnLoad_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Obrazy|*.png;*.jpg;*.jpeg;*.bmp" };
            if (dlg.ShowDialog() != true) return;   // użytkownik anulował wybór

            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;   // wczytaj od razu i zwolnij plik
                bmp.UriSource = new Uri(dlg.FileName);
                bmp.EndInit();

                ImgSource.Source = bmp;
                _gray = ToGray(bmp, out _w, out _h);
                ImgResult.Source = FromGray(_gray, _w, _h);
                ProgressRun.Value = 0;
                TxtStatus.Text = $"Wczytano: {Path.GetFileName(dlg.FileName)} ({_w} × {_h} px)";
            }
            catch (Exception ex)
            {
                // walidacja wejścia: uszkodzony plik albo plik, który nie jest obrazem
                MessageBox.Show("Nie udało się wczytać obrazu:\n" + ex.Message,
                                "Błąd", MessageBoxButton.OK, MessageBoxImage.Error);
                TxtStatus.Text = "Błąd wczytywania obrazu";
            }
        }

        /// <summary>
        /// Obsługa „Uruchom”: walidacja danych, N wywołań wybranej biblioteki w tle
        /// z pomiarem czasu każdego wywołania, wyświetlenie wyniku i zapis pomiaru.
        /// </summary>
        private async void BtnRun_Click(object sender, RoutedEventArgs e)
        {
            // --- walidacja wejścia ---
            if (_gray == null) { Warn("Najpierw wczytaj obraz."); return; }
            if (_w < SizeMin || _h < SizeMin || _w > SizeMax || _h > SizeMax)
            {
                Warn($"Obraz musi mieć wymiary od {SizeMin} do {SizeMax} px.");
                return;
            }
            if (!TryReadInt(TxtThreshold, ThresholdMin, ThresholdMax, "Próg", out int threshold)) return;
            if (!TryReadInt(TxtRuns, RunsMin, RunsMax, "Liczba powtórzeń", out int runs)) return;

            bool useAsm = RbAsm.IsChecked == true;
            SobelFunc? sobel = useAsm ? _sobelAsm : _sobelCs;
            string libName = useAsm ? "ASM" : "C#";
            if (sobel == null) { Warn($"Biblioteka {libName} nie jest załadowana."); return; }

            // lokalne kopie, żeby obliczenia w tle nie zależały od pól okna
            byte[] src = _gray;
            int w = _w, h = _h;
            var dst = new byte[w * h];

            ProgressRun.Maximum = runs;
            ProgressRun.Value = 0;
            var progress = new Progress<int>(done => ProgressRun.Value = done);
            TxtStatus.Text = $"Liczę: {libName}, {runs}× ...";
            SetBusy(true);

            double[] times;
            try
            {
                // obliczenia w osobnym wątku, żeby okno nie zamarzało
                times = await Task.Run(() => Measure(sobel, src, dst, w, h, threshold, runs, progress));
            }
            catch (Exception ex)
            {
                MessageBox.Show("Błąd podczas obliczeń:\n" + ex.Message,
                                "Błąd", MessageBoxButton.OK, MessageBoxImage.Error);
                TxtStatus.Text = "Błąd podczas obliczeń";
                return;
            }
            finally
            {
                SetBusy(false);
            }

            ImgResult.Source = FromGray(dst, w, h);

            double first = times[0];
            double avg = runs > 1 ? times.Skip(1).Average() : first;   // 1. przebieg z narzutem ładowania
            double min = times.Min();
            TxtStatus.Text = $"{libName} | {BuildConfig} | {w}×{h} px | próg {threshold} | {runs}× | " +
                             $"śr. {avg:F3} ms (bez 1.) | min {min:F3} ms | 1. przebieg {first:F3} ms";
            SaveMeasurement(libName, w, h, threshold, runs, avg, min, first);
        }

        /// <summary>
        /// Wywołuje filtr runs razy i mierzy czas KAŻDEGO wywołania osobno.
        /// Mierzone jest wyłącznie wywołanie biblioteki, bez odświeżania GUI.
        /// </summary>
        /// <param name="sobel">Funkcja filtru (C# albo ASM).</param>
        /// <param name="src">Obraz wejściowy Gray8, w*h bajtów (0..255).</param>
        /// <param name="dst">Tablica na wynik, w*h bajtów.</param>
        /// <param name="w">Szerokość, 3..16384.</param>
        /// <param name="h">Wysokość, 3..16384.</param>
        /// <param name="threshold">Próg, 0..2040.</param>
        /// <param name="runs">Liczba wywołań, 1..1000.</param>
        /// <param name="progress">Raport postępu: liczba wykonanych wywołań (1..runs).</param>
        /// <returns>Tablica runs czasów w milisekundach (wartości &gt; 0).</returns>
        private static double[] Measure(SobelFunc sobel, byte[] src, byte[] dst, int w, int h,
                                        int threshold, int runs, IProgress<int> progress)
        {
            var times = new double[runs];
            for (int i = 0; i < runs; i++)
            {
                long start = Stopwatch.GetTimestamp();
                sobel(src, dst, w, h, threshold);                        // tylko to jest mierzone
                long end = Stopwatch.GetTimestamp();
                times[i] = (end - start) * 1000.0 / Stopwatch.Frequency; // takty -> ms
                progress.Report(i + 1);                                  // poza pomiarem
            }
            return times;
        }

        /// <summary>
        /// Dopisuje pomiar do Dokumenty\SobelPomiary.csv (separator ;, przecinek dziesiętny).
        /// Przy pierwszym zapisie tworzy plik z nagłówkiem kolumn.
        /// </summary>
        /// <param name="lib">Biblioteka: "C#" albo "ASM".</param>
        /// <param name="w">Szerokość obrazu, 3..16384.</param>
        /// <param name="h">Wysokość obrazu, 3..16384.</param>
        /// <param name="threshold">Próg, 0..2040.</param>
        /// <param name="runs">Liczba wywołań, 1..1000.</param>
        /// <param name="avg">Średni czas bez 1. przebiegu, ms (&gt; 0).</param>
        /// <param name="min">Najkrótszy przebieg, ms (&gt; 0).</param>
        /// <param name="first">Pierwszy przebieg, ms (&gt; 0).</param>
        private void SaveMeasurement(string lib, int w, int h, int threshold, int runs,
                                     double avg, double min, double first)
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                                       "SobelPomiary.csv");
            var pl = CultureInfo.GetCultureInfo("pl-PL");
            try
            {
                bool newFile = !File.Exists(path);
                using var writer = new StreamWriter(path, append: true, System.Text.Encoding.UTF8);
                if (newFile)
                    writer.WriteLine("data;biblioteka;konfiguracja;szerokosc;wysokosc;piksele;prog;powtorzenia;sredni_ms;min_ms;pierwszy_ms");
                writer.WriteLine(string.Join(";",
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), lib, BuildConfig, w, h, (long)w * h,
                    threshold, runs, avg.ToString("F4", pl), min.ToString("F4", pl), first.ToString("F4", pl)));
            }
            catch (Exception ex)
            {
                TxtStatus.Text += " | nie zapisano pomiaru: " + ex.Message;
            }
        }

        /// <summary>Odczytuje liczbę całkowitą z pola; przy błędzie pokazuje komunikat i zaznacza pole.</summary>
        /// <param name="box">Pole tekstowe z liczbą.</param>
        /// <param name="min">Najmniejsza dozwolona wartość.</param>
        /// <param name="max">Największa dozwolona wartość.</param>
        /// <param name="name">Nazwa pola do komunikatu.</param>
        /// <param name="value">Wyjście: odczytana liczba (min..max), gdy wynik to true.</param>
        /// <returns>true, gdy w polu jest liczba z zakresu min..max.</returns>
        private static bool TryReadInt(TextBox box, int min, int max, string name, out int value)
        {
            if (int.TryParse(box.Text.Trim(), out value) && value >= min && value <= max)
                return true;

            MessageBox.Show($"{name} musi być liczbą całkowitą z zakresu {min}–{max}.",
                            "Błędne dane", MessageBoxButton.OK, MessageBoxImage.Warning);
            box.Focus();
            box.SelectAll();
            return false;
        }

        /// <summary>Blokuje przyciski na czas obliczeń (busy = true) i odblokowuje po nich.</summary>
        /// <param name="busy">true: trwają obliczenia; false: można znowu klikać.</param>
        private void SetBusy(bool busy)
        {
            BtnLoad.IsEnabled = !busy;
            BtnRun.IsEnabled = !busy;
            RbCs.IsEnabled = !busy && _sobelCs != null;
            RbAsm.IsEnabled = !busy && _sobelAsm != null;
        }

        /// <summary>Pokazuje ostrzeżenie o błędnych danych wejściowych.</summary>
        /// <param name="message">Treść komunikatu.</param>
        private static void Warn(string message)
        {
            MessageBox.Show(message, "Błędne dane", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
