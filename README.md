# ImageOrganizer

Aplicación de escritorio para Windows (WPF, .NET Core 3.1) que sirve para clasificar fotos rápidamente: muestra las imágenes de una carpeta una a una y permite enviar cada una a una subcarpeta con un solo clic.

## Funcionalidades

- **Clasificar en subcarpetas**: por cada subcarpeta de la carpeta escaneada aparece un botón; al pulsarlo, la imagen actual se mueve allí y se carga la siguiente.
- **Rotar** a izquierda o derecha (la rotación se guarda en el archivo original).
- **Saltar** imágenes: quedan marcadas como ignoradas y no vuelven a aparecer hasta pulsar *Reset Ignored Files in Folder*.
- **Deshacer** la última acción (mover, rotar o saltar).
- **Eliminar** la imagen actual o **abrirla** con el visor predeterminado de Windows.
- **Aviso de duplicados**: si una imagen tiene el mismo hash SHA-256 que la anterior, se muestra una notificación.
- **Fotos parecidas**: si la foto actual va seguida de otras muy parecidas (misma foto, misma pose), se muestran todas en mosaico ocupando la pantalla, marcadas por defecto; clic en una para verla en grande y otro clic para volver al mosaico. Al pulsar una subcarpeta se mueven todas las marcadas a la vez, y *Undo* las devuelve todas. El resto de botones actúan sobre la foto resaltada. Se consideran parecidas si se ven casi iguales o si se hicieron con pocos segundos de diferencia (ráfaga). Se activa o desactiva con el interruptor *Group similar photos* (On/Off) de la barra superior; desactivada, se va foto a foto. La sensibilidad y el estado inicial (`Enabled`) se ajustan en la sección `SimilarPhotos` de `appsettings.json`.
- **Orientación EXIF**: las fotos se muestran con la orientación correcta según sus metadatos.
- **Sobrescribir**: el interruptor *Overwrite* decide si se reemplaza un archivo que ya exista en la carpeta de destino.
- Recuerda las carpetas añadidas y vuelve a abrir la última al iniciar.

Formatos soportados: `.jpg`, `.jpeg`, `.jfif`, `.png`, `.bmp`, `.gif`.

## Requisitos

- Windows
- [.NET Core 3.1 SDK](https://dotnet.microsoft.com/download/dotnet/3.1)

## Compilar y ejecutar

```bash
dotnet build
dotnet run --project ImageOrganizer
```

También se puede abrir `ImageOrganizer.sln` con Visual Studio.

## Uso

1. Pulsa **Add Folder** y elige la carpeta con las fotos a clasificar. Esa carpeta debe contener las subcarpetas de destino.
2. Selecciona la carpeta en el desplegable y pulsa **Scan Folder**.
3. Para cada imagen, pulsa el botón de la subcarpeta de destino, o usa **Skip**, **Delete**, los botones de rotación o **Undo**.

En la parte inferior se ve el nombre del archivo actual y el progreso en la carpeta.

## Datos

El historial de acciones (carpetas, archivos ignorados y la pila de deshacer) se guarda en una base de datos SQLite en `%LOCALAPPDATA%\FileActionDB.db`. Para empezar de cero, basta con borrar ese archivo.

> ⚠️ **Eliminar** borra el archivo directamente (no va a la papelera) y no se puede deshacer. **Rotar** sobrescribe la imagen original; en `.bmp` y `.gif` la rotación no se guarda.
